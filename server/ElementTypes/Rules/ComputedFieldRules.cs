using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using Microsoft.Dynamics.AX.Metadata.Providers;
using XppVsCode.Server.Analysis;

namespace XppVsCode.Server.ElementTypes
{
    /// <summary>A computed column to check: a view's computed field or a data entity's unmapped field with IsComputedField Yes.</summary>
    public sealed class ComputedColumnReference
    {
        /// <summary>True for a data entity (or entity extension) field, false for a view (or view extension) field.</summary>
        public bool IsEntity;
        /// <summary>True when the field belongs to an extension of <see cref="ElementName"/>.</summary>
        public bool IsExtension;
        /// <summary>The view or entity the column belongs to (the base element for extensions).</summary>
        public string ElementName;
        public string FieldName;
        /// <summary>Path of the property in validation messages, e.g. Fields[X].ViewMethod.</summary>
        public string Path;
        /// <summary>The method reference: a method of the element, or 'Class::method'.</summary>
        public string Method;
        /// <summary>Methods a plain method name resolves to: the element's own methods (the candidate's, for the element being saved).</summary>
        public IEnumerable<AxMethod> ElementMethods;
    }

    /// <summary>Problems found with a computed column: errors refuse the save, warnings are reported.</summary>
    public sealed class ComputedFieldFindings
    {
        public List<ValidationIssue> Errors { get; } = new List<ValidationIssue>();
        public List<string> Warnings { get; } = new List<string>();
    }

    /// <summary>
    /// Rules for computed columns of views and data entities (a static method returning the SQL expression as str) and
    /// virtual fields of data entities (unmapped, IsComputedField No: set in X++ postLoad). Read through the metadata API.
    /// </summary>
    public interface IComputedFieldRules
    {
        /// <summary>Checks the method of a computed column: it must exist, be static and return str.</summary>
        ComputedFieldFindings CheckComputedColumn(IMetadataProvider provider, ComputedColumnReference column);

        /// <summary>
        /// Warnings for virtual fields of an entity: without a postLoad that sets them they are empty when read.
        /// <paramref name="entityMethods"/> are the entity's methods (null for an extension); Chain of Command classes of
        /// the entity count too.
        /// </summary>
        IReadOnlyList<string> VirtualFieldWarnings(IMetadataProvider provider, string entityName, IEnumerable<string> virtualFields,
            IEnumerable<AxMethod> entityMethods, bool isExtension);

        /// <summary>Whether an entity field is a virtual field (unmapped, IsComputedField not Yes).</summary>
        bool IsVirtualField(AxDataEntityViewField field);
    }

    /// <summary>
    /// Survey of PackagesLocalDirectory 10.0.2790.108 through the metadata API: 6,122 standard computed column methods
    /// resolve (3,684 of views, 3 of view extensions, 2,413 of entities, 22 of entity extensions) and every one is static
    /// and returns str. Entity methods never take parameters; view methods take none (3,585) or one (99: the union branch
    /// number, or a view type). Extensions reference 'Class::method' (21 of 25; a Chain of Command class of the base
    /// element or a static helper class) or a method of the base element (4). 1,174 of 1,326 virtual entity fields are on
    /// entities with postLoad; the one virtual field of an entity extension is set in a Chain of Command postLoad.
    /// </summary>
    public sealed class ComputedFieldRules : IComputedFieldRules
    {
        private readonly IChainOfCommandClasses _extensionClasses;

        public ComputedFieldRules(IChainOfCommandClasses extensionClasses)
        {
            _extensionClasses = extensionClasses ?? throw new ArgumentNullException(nameof(extensionClasses));
        }

        public ComputedFieldFindings CheckComputedColumn(IMetadataProvider provider, ComputedColumnReference column)
        {
            var findings = new ComputedFieldFindings();
            if (column == null) return findings;
            string what = (column.IsEntity ? "Computed entity field '" : "Computed view field '") + column.FieldName + "'";
            string reference = column.Method?.Trim();
            if (string.IsNullOrWhiteSpace(reference))
            {
                findings.Errors.Add(new ValidationIssue(column.Path, what + " requires " + PropertyName(column) + ". " + Example(column, null)
                    + (column.IsEntity ? " For a virtual field (value set in X++ postLoad) set isComputedField false instead." : "")));
                return findings;
            }

            AxMethod method;
            string owner;
            int separator = reference.IndexOf("::", StringComparison.Ordinal);
            if (separator >= 0)
            {
                string className = reference.Substring(0, separator).Trim();
                string methodName = reference.Substring(separator + 2).Trim();
                AxClass cls = ReadClass(provider, className);
                if (cls == null)
                {
                    findings.Errors.Add(new ValidationIssue(column.Path, what + ": class '" + className + "' of '" + reference + "' not found. "
                        + "Create the class first (xpp_create_object AxClass), then the field. " + Example(column, methodName)));
                    return findings;
                }
                method = FindMethod(cls.Methods, methodName);
                owner = "class '" + cls.Name + "'";
                if (method == null)
                {
                    findings.Errors.Add(new ValidationIssue(column.Path, what + ": method '" + methodName + "' not found on " + owner + ". " + Example(column, methodName)));
                    return findings;
                }
            }
            else
            {
                method = FindMethod(column.ElementMethods, reference);
                owner = (column.IsEntity ? "entity '" : "view '") + column.ElementName + "'";
                if (method == null)
                {
                    string hint = "";
                    if (column.IsExtension)
                    {
                        var coc = ExtensionClasses(provider, column).FirstOrDefault(c => FindMethod(c.Methods, reference) != null);
                        if (coc != null)
                            hint = " It is a method of the extension class '" + coc.Name + "': reference it as '" + coc.Name + "::" + reference
                                + "' (standard extensions do, 21 of 25).";
                    }
                    findings.Errors.Add(new ValidationIssue(column.Path, PropertyName(column) + " '" + reference + "' does not exist in Methods on " + owner + "."
                        + hint + " " + Example(column, reference)));
                    return findings;
                }
            }

            var signature = XppSignature.Parse(method.Source);
            if (signature == null) return findings;
            if (!signature.IsStatic)
                findings.Errors.Add(new ValidationIssue(column.Path, what + ": method '" + method.Name + "' on " + owner + " must be static: it returns the "
                    + "column's SQL when the " + (column.IsEntity ? "entity" : "view") + " is synchronized, not a value per record (all 6,122 standard "
                    + "computed column methods are static). " + Example(column, method.Name)));
            if (!string.Equals(signature.ReturnType, "str", StringComparison.OrdinalIgnoreCase))
                findings.Errors.Add(new ValidationIssue(column.Path, what + ": method '" + method.Name + "' on " + owner + " returns " + signature.ReturnType
                    + "; it must return str, the SQL expression of the column (all 6,122 standard computed column methods do). " + Example(column, method.Name)));
            if (findings.Errors.Count > 0) return findings;

            var parameters = signature.ParameterTypes;
            if (column.IsEntity && parameters.Count > 0)
                findings.Warnings.Add(what + ": method '" + method.Name + "' takes parameters (" + string.Join(", ", parameters)
                    + "); entities call it without arguments (none of the 2,435 standard entity computed column methods takes any).");
            else if (!column.IsEntity && parameters.Count > 1)
                findings.Warnings.Add(what + ": method '" + method.Name + "' takes " + parameters.Count + " parameters (" + string.Join(", ", parameters)
                    + "); standard view methods take none, or one (the branch number of a union query).");
            return findings;
        }

        public IReadOnlyList<string> VirtualFieldWarnings(IMetadataProvider provider, string entityName, IEnumerable<string> virtualFields,
            IEnumerable<AxMethod> entityMethods, bool isExtension)
        {
            var names = (virtualFields ?? Enumerable.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (names.Count == 0 || string.IsNullOrWhiteSpace(entityName)) return Array.Empty<string>();
            if (FindMethod(entityMethods, "postLoad") != null) return Array.Empty<string>();
            if (_extensionClasses.ExtensionClassesOf(provider, entityName, "tableStr", "dataEntityViewStr").Any(c => FindMethod(c.Methods, "postLoad") != null))
                return Array.Empty<string>();

            string list = string.Join(", ", names.Take(10)) + (names.Count > 10 ? ", ..." : "");
            string where = isExtension
                ? "no Chain of Command class of entity '" + entityName + "' ([ExtensionOf(tableStr(" + entityName + "))] final class " + entityName
                    + "<Suffix>_Extension) has postLoad"
                : "entity '" + entityName + "' has no postLoad method";
            string example = isExtension
                ? "public void postLoad() { next postLoad(); this." + names[0] + " = ...; }"
                : "public void postLoad() { super(); this." + names[0] + " = ...; }";
            return new[]
            {
                "Virtual field(s) " + list + " (unmapped, IsComputedField No) are empty when read: " + where + ". Set them there, e.g. " + example
                + " (1,174 of 1,326 standard virtual fields are on entities with postLoad). postLoad runs in X++ for every row read, and the "
                + "fields can't be filtered or sorted in OData or SQL; when the value can be written as SQL, use a computed column instead "
                + "(isComputedField true + computedFieldMethod). A writable virtual field is consumed in mapEntityToDataSource (or "
                + "insertEntityDataSource/updateEntityDataSource); set AllowEdit No when it is read-only.",
            };
        }

        public bool IsVirtualField(AxDataEntityViewField field) =>
            field is AxDataEntityViewUnmappedField unmapped && unmapped.IsComputedField != Microsoft.Dynamics.AX.Metadata.Core.MetaModel.NoYes.Yes;

        private IEnumerable<AxClass> ExtensionClasses(IMetadataProvider provider, ComputedColumnReference column) =>
            column.IsEntity
                ? _extensionClasses.ExtensionClassesOf(provider, column.ElementName, "tableStr", "dataEntityViewStr")
                : _extensionClasses.ExtensionClassesOf(provider, column.ElementName, "viewStr");

        private static string PropertyName(ComputedColumnReference column) =>
            column.IsEntity ? "ComputedFieldMethod" : "ViewMethod";

        // How to write the method, as standard objects do (WHSInboundShipmentOrderLineEntity, CustAgingLegalEntityViewCredMan_Extension,
        // InventQualityOrderHeaderEntity_WarehouseOrders_Extension).
        private static string Example(ComputedColumnReference column, string methodName)
        {
            string name = string.IsNullOrWhiteSpace(methodName) ? column.FieldName + "Definition" : methodName;
            string element = column.ElementName ?? "X";
            string body = column.IsEntity
                ? "return SysComputedColumn::returnField(tableStr(" + element + "), dataEntityDataSourceStr(" + element + ", <DataSource>), fieldStr(<Table>, <Field>));"
                : "return SysComputedColumn::returnField(tableStr(" + element + "), identifierStr(<DataSource>), fieldStr(<Table>, <Field>));";
            string signature = "private static str " + name + "() { " + body + " }";
            if (!column.IsExtension)
                return "Write it on the " + (column.IsEntity ? "entity" : "view") + ": " + signature
                    + " and set " + PropertyName(column) + " '" + name + "'.";
            string intrinsic = column.IsEntity ? "tableStr" : "viewStr";
            return "For an extension write it in a class, e.g. [ExtensionOf(" + intrinsic + "(" + element + "))] final class " + element
                + "<Suffix>_Extension { " + signature + " }, and reference it as '" + element + "<Suffix>_Extension::" + name + "'"
                + (column.IsEntity ? " (computedFieldMethod)." : " (viewMethod; it is saved in the field's Method property).");
        }

        private static AxMethod FindMethod(IEnumerable<AxMethod> methods, string name) =>
            methods?.FirstOrDefault(m => m != null && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

        private static AxClass ReadClass(IMetadataProvider provider, string name)
        {
            if (provider?.Classes == null || string.IsNullOrWhiteSpace(name)) return null;
            try { return provider.Classes.Read(name); } catch { return null; }
        }
    }
}
