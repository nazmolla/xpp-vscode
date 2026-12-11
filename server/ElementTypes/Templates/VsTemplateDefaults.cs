using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.Collections;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes.Templates
{
    /// <summary>
    /// First-party instantiation helpers reproducing Visual Studio's exact <c>ItemCreationWizard</c>,
    /// <c>ConverterUtility.CreateDefaultRuntimeTypeInstance</c>, <c>WorkflowItemWizard</c>, and
    /// <c>AddResourceOrLabelArtifact</c> defaults (verified against D365FO 10.0.2790.108).
    ///
    /// HARD RULE: Uses ONLY <c>Microsoft.Dynamics.AX.Metadata.dll</c> and <c>Microsoft.Dynamics.AX.Metadata.Core.dll</c>.
    /// Never references <c>EnvDTE</c>, <c>Microsoft.VisualStudio.*</c>, or <c>Microsoft.Dynamics.Framework.Tools.*</c>.
    ///
    /// ============================================================================================================
    /// VISUAL STUDIO ITEMCREATIONWIZARD &amp; MODELCONVERTER DEFAULT REFERENCE TABLE (10.0.2790.108)
    /// ============================================================================================================
    /// VS Template (.vstemplate)                    | Runtime Ax* Type                         | Non-Blank Defaults Set by VS
    /// ---------------------------------------------|------------------------------------------|---------------------------------------------------------
    /// Class.vstemplate                             | AxClass                                  | Declaration = "internal final class {Name}\n{\n}"
    /// Interface.vstemplate                         | AxClass                                  | IsInterface = true; Declaration = "interface {Name}\n{\n}"
    /// RunnableClass.vstemplate                     | AxClass                                  | Declaration = "internal final class {Name}\n{\n}";
    ///                                              |                                          | Methods = [ main(Args _args) ]
    /// TestClass.vstemplate                         | AxClass                                  | Declaration = "public class {Name} extends SysTestCase";
    ///                                              |                                          | Methods = [ MyTest ([SysTestMethod]), setup, tearDown,
    ///                                              |                                          |   setupTestCase, teardownTestCase ]
    /// Table.vstemplate                             | AxTable                                  | AllowRowVersionChangeTracking = NoYes.Yes;
    ///                                              |                                          | FieldGroups = [ AutoReport, AutoLookup,
    ///                                              |                                          |   AutoIdentification (AutoPopulate=Yes), AutoSummary,
    ///                                              |                                          |   AutoBrowse ];
    ///                                              |                                          | Declaration = "public class {Name} extends common\n{\n}";
    ///                                              |                                          | Methods = [ shouldThrowExceptionOnZeroDelete() -> true ]
    /// View.vstemplate                              | AxView                                   | ViewMetadata.Name = "Metadata"; 5 Auto* FieldGroups;
    ///                                              |                                          | Declaration = "public class {Name} extends common\n{\n}"
    /// DataEntityView.vstemplate                    | AxDataEntityView                         | ViewMetadata.Name = "Metadata"; ViewMetadata.Methods =
    ///                                              |                                          |   [ classDeclaration: "[Query]\npublic class Metadata..." ];
    ///                                              |                                          | 5 Auto* FieldGroups; Declaration = "... extends common"
    /// CompositeDataEntityView.vstemplate           | AxCompositeDataEntityView                | Declaration = "[CompositeDataEntityView]\npublic class {Name}\n{\n}"
    /// AggregateDataEntity.vstemplate               | AxAggregateDataEntity                    | AggregateViewDataSource.Name = "DataSource";
    ///                                              |                                          | IsReadOnly = NoYes.Yes; 5 Auto* FieldGroups;
    ///                                              |                                          | Declaration = "public class {Name} extends common\n{\n}"
    /// Map.vstemplate                               | AxMap                                    | Declaration = "public class {Name} extends common\n{\n}"
    /// Query.vstemplate                             | AxQuerySimple                            | Methods = [ classDeclaration: "[Query]\npublic class {Name} extends QueryRun\n{\n}" ]
    /// QueryComposite.vstemplate                    | AxQueryComposite                         | Methods = [ classDeclaration: "[Query]\npublic class {Name} extends QueryRun\n{\n}" ]
    /// Form.vstemplate                              | AxForm                                   | Design.Name = "FormDesign";
    ///                                              |                                          | Methods = [ classDeclaration: "[Form]\npublic class {Name} extends FormRun\n{\n}" ]
    /// BaseEnum.vstemplate                          | AxEnum                                   | UseEnumValue = NoYes.No; IsExtensible = true
    /// EdtTime.vstemplate                           | AxEdtTime                                | Extends = "TimeOfDay"
    /// EdtString/Int/Int64/Real/Enum/Date/          | AxEdtString / AxEdtInt / AxEdtInt64 /    | Name = {Name}
    ///   UtcDateTime/Guid/Container.vstemplate      |   AxEdtReal / AxEdtEnum / AxEdtDate /    |
    ///                                              |   AxEdtUtcDateTime / AxEdtGuid /         |
    ///                                              |   AxEdtContainer                         |
    /// Report.vstemplate                            | AxReport                                 | DefaultParameterGroup.Name = "Parameters"
    /// ReportLayoutTemplate.vstemplate              | AxReportLayoutTemplate                   | Body/PageHeader/Footer section borders (Black/None/1pt);
    ///                                              |                                          | HeaderTemplate (CompanyName, ReportTitle 14pt Bold,
    ///                                              |                                          |   DateTime/PageNumber 8pt Bold, SeparatorLine Visible);
    ///                                              |                                          | FooterTemplate (UserId/DateTime/PageNumber 8pt Bold,
    ///                                              |                                          |   SeparatorLine Black); ParameterRowStyle (8pt Bold Italic)
    /// AggregateMeasurement.vstemplate              | AxAggregateMeasurement                   | MeasureGroups = [ AxMeasureGroup { Name = "MeasureGroup1" } ]
    /// WorkflowApproval.vstemplate                  | AxWorkflowApproval                       | Approve (Name="Approve", Type=Complete);
    ///                                              |                                          | Deny (Name="Deny", Type=Deny, Enabled=No);
    ///                                              |                                          | Reject (Name="Reject", Type=Return);
    ///                                              |                                          | RequestChange (Name="RequestChange", Type=RequestChange)
    /// PCFControlResource.vstemplate                | AxResource                               | TypeOfResource = ResourceType.PCFControl (16)
    /// LabelFiles.vstemplate                        | AxLabelFile                              | Name = "{Id}_{Lang}"; LabelFileId = {Id}; Language = {Lang};
    ///                                              |                                          | LabelContentFileName = "{Id}.{Lang}.label.txt"
    /// All other 51 root &amp; extension types          | Corresponding Ax* / Ax*Extension         | Name = {Name} (constructor defaults preserved)
    /// ============================================================================================================
    /// </summary>
    public static class VsTemplateDefaults
    {
        public sealed class VsTemplateSummary
        {
            public VsTemplateSummary(string objectType, string vsTemplateName, Type clrType, string defaultsSummary)
            {
                ObjectType = objectType;
                VsTemplateName = vsTemplateName;
                ClrType = clrType;
                DefaultsSummary = defaultsSummary;
            }

            public string ObjectType { get; }
            public string VsTemplateName { get; }
            public Type ClrType { get; }
            public string DefaultsSummary { get; }
        }

        public static IReadOnlyList<VsTemplateSummary> ReferenceTable { get; } = new ReadOnlyCollection<VsTemplateSummary>(new[]
        {
            new VsTemplateSummary("AxClass", "Class.vstemplate", typeof(AxClass), "Declaration = 'internal final class {Name}\\n{\\n}'"),
            new VsTemplateSummary("AxClass:Interface", "Interface.vstemplate", typeof(AxClass), "IsInterface = true; Declaration = 'interface {Name}\\n{\\n}'"),
            new VsTemplateSummary("AxClass:Runnable", "RunnableClass.vstemplate", typeof(AxClass), "Declaration = 'internal final class {Name}\\n{\\n}'; Method 'main(Args _args)'"),
            new VsTemplateSummary("AxClass:Test", "TestClass.vstemplate", typeof(AxClass), "Declaration extends SysTestCase; Methods MyTest ([SysTestMethod]), setup, tearDown, setupTestCase, teardownTestCase"),
            new VsTemplateSummary("AxTable", "Table.vstemplate", typeof(AxTable), "AllowRowVersionChangeTracking = Yes; 5 Auto* FieldGroups (AutoIdentification.AutoPopulate = Yes); Declaration extends common; shouldThrowExceptionOnZeroDelete()"),
            new VsTemplateSummary("AxView", "View.vstemplate", typeof(AxView), "ViewMetadata.Name = 'Metadata'; 5 Auto* FieldGroups; Declaration extends common"),
            new VsTemplateSummary("AxDataEntityView", "DataEntityView.vstemplate", typeof(AxDataEntityView), "ViewMetadata.Name = 'Metadata' + classDeclaration; 5 Auto* FieldGroups; Declaration extends common"),
            new VsTemplateSummary("AxCompositeDataEntityView", "CompositeDataEntityView.vstemplate", typeof(AxCompositeDataEntityView), "Declaration = '[CompositeDataEntityView]\\npublic class {Name}\\n{\\n}'"),
            new VsTemplateSummary("AxAggregateDataEntity", "AggregateDataEntity.vstemplate", typeof(AxAggregateDataEntity), "AggregateViewDataSource.Name = 'DataSource'; IsReadOnly = Yes; 5 Auto* FieldGroups; Declaration extends common"),
            new VsTemplateSummary("AxMap", "Map.vstemplate", typeof(AxMap), "Declaration = 'public class {Name} extends common\\n{\\n}'"),
            new VsTemplateSummary("AxQuerySimple", "Query.vstemplate", typeof(AxQuerySimple), "Methods = [ classDeclaration: '[Query]\\npublic class {Name} extends QueryRun\\n{\\n}' ]"),
            new VsTemplateSummary("AxQueryComposite", "QueryComposite.vstemplate", typeof(AxQueryComposite), "Methods = [ classDeclaration: '[Query]\\npublic class {Name} extends QueryRun\\n{\\n}' ]"),
            new VsTemplateSummary("AxForm", "Form.vstemplate", typeof(AxForm), "Design.Name = 'FormDesign'; Methods = [ classDeclaration: '[Form]\\npublic class {Name} extends FormRun\\n{\\n}' ]"),
            new VsTemplateSummary("AxEnum", "BaseEnum.vstemplate", typeof(AxEnum), "UseEnumValue = No; IsExtensible = true"),
            new VsTemplateSummary("AxEdtTime", "EdtTime.vstemplate", typeof(AxEdtTime), "Extends = 'TimeOfDay'"),
            new VsTemplateSummary("AxEdt", "Edt*.vstemplate", typeof(AxEdt), "10 concrete subtypes (String, Int, Int64, Real, Enum, Date, UtcDateTime, Time, Guid, Container)"),
            new VsTemplateSummary("AxReport", "Report.vstemplate", typeof(AxReport), "DefaultParameterGroup.Name = 'Parameters'"),
            new VsTemplateSummary("AxReportLayoutTemplate", "ReportLayoutTemplate.vstemplate", typeof(AxReportLayoutTemplate), "Section border styles, HeaderTemplate (CompanyName/ReportTitle/DateTime/PageNumber/SeparatorLine), FooterTemplate, ParameterRowStyle"),
            new VsTemplateSummary("AxAggregateMeasurement", "AggregateMeasurement.vstemplate", typeof(AxAggregateMeasurement), "MeasureGroups = [ AxMeasureGroup { Name = 'MeasureGroup1' } ]"),
            new VsTemplateSummary("AxWorkflowApproval", "WorkflowApproval.vstemplate", typeof(AxWorkflowApproval), "Outcomes Approve (Complete), Deny (Deny, disabled), Reject (Return), RequestChange (RequestChange)"),
            new VsTemplateSummary("AxResource", "Resource.vstemplate / PCFControlResource.vstemplate", typeof(AxResource), "Name = {Name}; PCFControlResource sets TypeOfResource = ResourceType.PCFControl"),
            new VsTemplateSummary("AxLabelFile", "LabelFiles.vstemplate", typeof(AxLabelFile), "Name = '{Id}_{Language}'; LabelFileId = {Id}; Language = {Language}"),
        });

        // ── Classes & Code ──

        public static AxClass CreateClass(string name)
        {
            RequireName(name);
            return new AxClass
            {
                Name = name,
                Declaration = "internal final class " + name + "\n{\n}"
            };
        }

        public static AxClass CreateInterface(string name)
        {
            RequireName(name);
            return new AxClass
            {
                Name = name,
                IsInterface = true,
                Declaration = "interface " + name + "\n{\n}"
            };
        }

        public static AxClass CreateRunnableClass(string name)
        {
            RequireName(name);
            var cls = new AxClass
            {
                Name = name,
                Declaration = "internal final class " + name + "\n{\n}"
            };
            cls.Methods.Add(new AxMethod
            {
                Name = "main",
                Source = "\n    /// <summary>\n"
                    + "    /// Class entry point. The system will call this method when a designated menu\n"
                    + "    /// is selected or when execution starts and this class is set as the startup class.\n"
                    + "    /// </summary>\n"
                    + "    /// <param name = \"_args\">The specified arguments.</param>\n"
                    + "    public static void main(Args _args)\n"
                    + "    {\n"
                    + "    }"
            });
            return cls;
        }

        public static AxClass CreateTestClass(string name)
        {
            RequireName(name);
            var cls = new AxClass
            {
                Name = name,
                Declaration = "// Prefer the name of the class or area being tested with the Test suffix.\n"
                    + "// The test class must transitively extend the SysTestCase class.\n"
                    + "// You can find more information here: https://docs.microsoft.com/en-us/dynamicsax-2012/developer/unit-test-framework\n"
                    + "public class " + name + " extends SysTestCase\n{\n}"
            };
            cls.Methods.Add(new AxMethod
            {
                Name = "MyTest",
                Source = "\n    // Test methods must be public, take no parameters and return void.\n"
                    + "    [SysTestMethod]\n"
                    + "    public void MyTest()\n"
                    + "    {\n"
                    + "        // Use the assert* functions to check the outcomes.\n"
                    + "        this.assertNotNull(null);\n"
                    + "    }"
            });
            cls.Methods.Add(new AxMethod
            {
                Name = "setup",
                Source = "\n    public void setup()\n"
                    + "    {\n"
                    + "        // This method will be called before every test method.\n"
                    + "        super();\n"
                    + "    }"
            });
            cls.Methods.Add(new AxMethod
            {
                Name = "tearDown",
                Source = "\n    public void tearDown()\n"
                    + "    {\n"
                    + "        // This method will be called after each test method\n"
                    + "        super();\n"
                    + "    }"
            });
            cls.Methods.Add(new AxMethod
            {
                Name = "setupTestCase",
                Source = "\n    public void setupTestCase()\n"
                    + "    {\n"
                    + "        // This method is run before any test method\n"
                    + "        super();\n"
                    + "    }"
            });
            cls.Methods.Add(new AxMethod
            {
                Name = "teardownTestCase",
                Source = "\n    public void teardownTestCase()\n"
                    + "    {\n"
                    + "        // This method is run post all test methods.\n"
                    + "        super();\n"
                    + "    }"
            });
            return cls;
        }

        public static AxClass CreateClassFromProperties(string name, IReadOnlyDictionary<string, string> properties = null)
        {
            if (TryGet(properties, "IsInterface", out string isInterface)
                && ("true".Equals(isInterface, StringComparison.OrdinalIgnoreCase) || "yes".Equals(isInterface, StringComparison.OrdinalIgnoreCase)))
            {
                return CreateInterface(name);
            }
            if (TryGet(properties, "Template", out string template) || TryGet(properties, "ClassKind", out template))
            {
                if ("Interface".Equals(template, StringComparison.OrdinalIgnoreCase)) return CreateInterface(name);
                if ("Runnable".Equals(template, StringComparison.OrdinalIgnoreCase) || "RunnableClass".Equals(template, StringComparison.OrdinalIgnoreCase)) return CreateRunnableClass(name);
                if ("Test".Equals(template, StringComparison.OrdinalIgnoreCase) || "TestClass".Equals(template, StringComparison.OrdinalIgnoreCase)) return CreateTestClass(name);
            }
            return CreateClass(name);
        }

        // ── Data Model ──

        public static void PopulateStandardFieldGroups(KeyedObjectCollection<AxTableFieldGroup> fieldGroups)
        {
            if (fieldGroups == null) return;
            AddFieldGroupIfMissing(fieldGroups, "AutoReport", NoYes.No);
            AddFieldGroupIfMissing(fieldGroups, "AutoLookup", NoYes.No);
            AddFieldGroupIfMissing(fieldGroups, "AutoIdentification", NoYes.Yes);
            AddFieldGroupIfMissing(fieldGroups, "AutoSummary", NoYes.No);
            AddFieldGroupIfMissing(fieldGroups, "AutoBrowse", NoYes.No);
        }

        private static void AddFieldGroupIfMissing(KeyedObjectCollection<AxTableFieldGroup> fieldGroups, string groupName, NoYes autoPopulate)
        {
            if (fieldGroups.Contains(groupName)) return;
            fieldGroups.Add(new AxTableFieldGroup
            {
                Name = groupName,
                AutoPopulate = autoPopulate
            });
        }

        public static AxTable CreateTable(string name, bool includeZeroDeleteMethod = false)
        {
            RequireName(name);
            var table = new AxTable
            {
                Name = name,
                AllowRowVersionChangeTracking = NoYes.Yes,
                Declaration = "public class " + name + " extends common\n{\n}"
            };
            PopulateStandardFieldGroups(table.FieldGroups);
            if (includeZeroDeleteMethod)
            {
                table.Methods.Add(new AxMethod
                {
                    Name = "shouldThrowExceptionOnZeroDelete",
                    Source = "\n    /// <summary>\n"
                        + "    /// Determines if concurrent deletes should throw exception.\n"
                        + "    /// </summary>\n"
                        + "    /// <returns>true, if exception should be thrown; otherwise, false.</returns>\n"
                        + "    public boolean shouldThrowExceptionOnZeroDelete()\n"
                        + "    {\n"
                        + "        return true;\n"
                        + "    }"
                });
            }
            return table;
        }

        public static AxView CreateView(string name)
        {
            RequireName(name);
            var view = new AxView
            {
                Name = name,
                Declaration = "public class " + name + " extends common\n{\n}"
            };
            if (view.ViewMetadata == null) view.ViewMetadata = new AxQuerySimple();
            view.ViewMetadata.Name = "Metadata";
            PopulateStandardFieldGroups(view.FieldGroups);
            return view;
        }

        public static AxMap CreateMap(string name)
        {
            RequireName(name);
            return new AxMap
            {
                Name = name,
                Declaration = "public class " + name + " extends common\n{\n}"
            };
        }

        public static AxDataEntityView CreateDataEntityView(string name)
        {
            RequireName(name);
            var entity = new AxDataEntityView
            {
                Name = name,
                Declaration = "public class " + name + " extends common\n{\n}"
            };
            if (entity.ViewMetadata == null) entity.ViewMetadata = new AxQuerySimple();
            entity.ViewMetadata.Name = "Metadata";
            entity.ViewMetadata.Methods.Add(new AxMethod
            {
                Name = "classDeclaration",
                Source = "[Query]\npublic class Metadata extends QueryRun\n{\n}\n"
            });
            PopulateStandardFieldGroups(entity.FieldGroups);
            return entity;
        }

        public static AxCompositeDataEntityView CreateCompositeDataEntityView(string name)
        {
            RequireName(name);
            return new AxCompositeDataEntityView
            {
                Name = name,
                Declaration = "[CompositeDataEntityView]\npublic class " + name + "\n{\n}"
            };
        }

        public static AxAggregateDataEntity CreateAggregateDataEntity(string name)
        {
            RequireName(name);
            var entity = new AxAggregateDataEntity
            {
                Name = name,
                IsReadOnly = NoYes.Yes,
                Declaration = "public class " + name + " extends common\n{\n}"
            };
            if (entity.AggregateViewDataSource == null) entity.AggregateViewDataSource = new AxAggregateViewDataSource();
            entity.AggregateViewDataSource.Name = "DataSource";
            PopulateStandardFieldGroups(entity.FieldGroups);
            return entity;
        }

        public static AxQuerySimple CreateQuerySimple(string name)
        {
            RequireName(name);
            var query = new AxQuerySimple { Name = name };
            query.Methods.Add(new AxMethod
            {
                Name = "classDeclaration",
                Source = "[Query]\npublic class " + name + " extends QueryRun\n{\n}\n"
            });
            return query;
        }

        public static AxQueryComposite CreateQueryComposite(string name)
        {
            RequireName(name);
            var query = new AxQueryComposite { Name = name };
            query.Methods.Add(new AxMethod
            {
                Name = "classDeclaration",
                Source = "[Query]\npublic class " + name + " extends QueryRun\n{\n}\n"
            });
            return query;
        }

        public static AxQuery CreateQuery(string name, IReadOnlyDictionary<string, string> properties = null)
        {
            if (TryGet(properties, "QueryType", out string qt) && "Composite".Equals(qt, StringComparison.OrdinalIgnoreCase))
                return CreateQueryComposite(name);
            if (properties != null && properties.Keys.Any(k => "Query".Equals(k, StringComparison.OrdinalIgnoreCase)))
                return CreateQueryComposite(name);
            return CreateQuerySimple(name);
        }

        public static AxTableCollection CreateTableCollection(string name)
        {
            RequireName(name);
            return new AxTableCollection { Name = name };
        }

        // ── Base Types (Enums & EDTs) ──

        public static AxEnum CreateEnum(string name)
        {
            RequireName(name);
            return new AxEnum
            {
                Name = name,
                UseEnumValue = NoYes.No,
                IsExtensible = true
            };
        }

        public static AxEdtString CreateEdtString(string name) { RequireName(name); return new AxEdtString { Name = name }; }
        public static AxEdtInt CreateEdtInt(string name) { RequireName(name); return new AxEdtInt { Name = name }; }
        public static AxEdtInt64 CreateEdtInt64(string name) { RequireName(name); return new AxEdtInt64 { Name = name }; }
        public static AxEdtReal CreateEdtReal(string name) { RequireName(name); return new AxEdtReal { Name = name }; }
        public static AxEdtEnum CreateEdtEnum(string name) { RequireName(name); return new AxEdtEnum { Name = name }; }
        public static AxEdtDate CreateEdtDate(string name) { RequireName(name); return new AxEdtDate { Name = name }; }
        public static AxEdtUtcDateTime CreateEdtUtcDateTime(string name) { RequireName(name); return new AxEdtUtcDateTime { Name = name }; }
        public static AxEdtTime CreateEdtTime(string name) { RequireName(name); return new AxEdtTime { Name = name, Extends = "TimeOfDay" }; }
        public static AxEdtGuid CreateEdtGuid(string name) { RequireName(name); return new AxEdtGuid { Name = name }; }
        public static AxEdtContainer CreateEdtContainer(string name) { RequireName(name); return new AxEdtContainer { Name = name }; }

        public static AxEdt CreateEdt(string name, IReadOnlyDictionary<string, string> properties = null)
        {
            RequireName(name);
            string kind = null;
            if (!TryGet(properties, "EdtType", out kind) || string.IsNullOrWhiteSpace(kind))
                kind = properties != null && properties.Keys.Any(k => "EnumType".Equals(k, StringComparison.OrdinalIgnoreCase)) ? "Enum" : "String";

            if (kind.StartsWith("AxEdt", StringComparison.OrdinalIgnoreCase))
                kind = kind.Substring("AxEdt".Length);
            if ("DateTime".Equals(kind, StringComparison.OrdinalIgnoreCase))
                kind = "UtcDateTime";
            if ("Integer".Equals(kind, StringComparison.OrdinalIgnoreCase))
                kind = "Int";
            if ("Integer64".Equals(kind, StringComparison.OrdinalIgnoreCase))
                kind = "Int64";

            switch (kind.ToLowerInvariant())
            {
                case "string": return CreateEdtString(name);
                case "int": return CreateEdtInt(name);
                case "int64": return CreateEdtInt64(name);
                case "real": return CreateEdtReal(name);
                case "enum": return CreateEdtEnum(name);
                case "date": return CreateEdtDate(name);
                case "utcdatetime": return CreateEdtUtcDateTime(name);
                case "time": return CreateEdtTime(name);
                case "guid": return CreateEdtGuid(name);
                case "container": return CreateEdtContainer(name);
                default:
                    throw new ArgumentException("Unknown EdtType '" + kind + "'. Allowed values: String, Int, Int64, Real, Enum, Date, UtcDateTime, Time, Guid, Container.");
            }
        }

        // ── User Interface ──

        public static AxForm CreateForm(string name)
        {
            RequireName(name);
            var form = new AxForm { Name = name };
            if (form.Design == null) form.Design = new AxFormDesign();
            form.Design.Name = "FormDesign";
            form.Methods.Add(new AxMethod
            {
                Name = "classDeclaration",
                Source = "[Form]\npublic class " + name + " extends FormRun\n{\n}\n"
            });
            return form;
        }

        public static AxFormPart CreateFormPart(string name) { RequireName(name); return new AxFormPart { Name = name }; }
        public static AxInfoPart CreateInfoPart(string name) { RequireName(name); return new AxInfoPart { Name = name }; }
        public static AxPartCue CreatePartCue(string name) { RequireName(name); return new AxPartCue { Name = name }; }
        public static AxPartCueGroup CreatePartCueGroup(string name) { RequireName(name); return new AxPartCueGroup { Name = name }; }
        public static AxMenu CreateMenu(string name) { RequireName(name); return new AxMenu { Name = name }; }
        public static AxMenuItemDisplay CreateMenuItemDisplay(string name) { RequireName(name); return WithLicenses(new AxMenuItemDisplay { Name = name }); }
        public static AxMenuItemAction CreateMenuItemAction(string name) { RequireName(name); return WithLicenses(new AxMenuItemAction { Name = name, ObjectType = MenuItemObjectType.Class }); }
        public static AxMenuItemOutput CreateMenuItemOutput(string name) { RequireName(name); return WithLicenses(new AxMenuItemOutput { Name = name, ObjectType = MenuItemObjectType.Class }); }

        // Most standard menu items set View Universal / Maintain Enterprise (display 5,753 of 12,466, output 1,072 of 1,435;
        // action Maintain Enterprise 2,180 of 4,522) and action/output items run a class (4,416 and 1,036). Explicit
        // properties override these defaults.
        private static T WithLicenses<T>(T item) where T : AxMenuItem
        {
            SetEnumIfPresent(item, "ViewUserLicense", "Universal");
            SetEnumIfPresent(item, "MaintainUserLicense", "Enterprise");
            return item;
        }

        // Ignores properties or values this platform version lacks.
        private static void SetEnumIfPresent(object item, string property, string value)
        {
            var prop = item?.GetType().GetProperty(property);
            if (prop == null || !prop.CanWrite) return;
            if (prop.PropertyType.IsEnum && Enum.GetNames(prop.PropertyType).Contains(value))
                prop.SetValue(item, Enum.Parse(prop.PropertyType, value));
            else if (prop.PropertyType == typeof(string))
                prop.SetValue(item, value);
        }
        public static AxTile CreateTile(string name) { RequireName(name); return new AxTile { Name = name }; }

        // ── Security & Configuration ──

        public static AxSecurityPrivilege CreateSecurityPrivilege(string name) { RequireName(name); return new AxSecurityPrivilege { Name = name }; }
        public static AxSecurityDuty CreateSecurityDuty(string name) { RequireName(name); return new AxSecurityDuty { Name = name }; }
        public static AxSecurityRole CreateSecurityRole(string name) { RequireName(name); return new AxSecurityRole { Name = name }; }
        public static AxSecurityPolicy CreateSecurityPolicy(string name) { RequireName(name); return new AxSecurityPolicy { Name = name }; }
        public static AxSecurityDirectAccessPermission CreateSecurityDirectAccessPermission(string name) { RequireName(name); return new AxSecurityDirectAccessPermission { Name = name }; }
        public static AxConfigurationKey CreateConfigurationKey(string name) { RequireName(name); return new AxConfigurationKey { Name = name }; }
        public static AxConfigurationKeyGroup CreateConfigurationKeyGroup(string name) { RequireName(name); return new AxConfigurationKeyGroup { Name = name }; }
        public static AxLicenseCode CreateLicenseCode(string name) { RequireName(name); return new AxLicenseCode { Name = name }; }

        // ── Services ──

        public static AxService CreateService(string name) { RequireName(name); return new AxService { Name = name }; }
        public static AxServiceGroup CreateServiceGroup(string name) { RequireName(name); return new AxServiceGroup { Name = name, AutoDeploy = NoYes.Yes }; }

        // ── Workflow ──

        public static AxWorkflowCategory CreateWorkflowCategory(string name) { RequireName(name); return new AxWorkflowCategory { Name = name }; }
        public static AxWorkflowTemplate CreateWorkflowTemplate(string name) { RequireName(name); return new AxWorkflowTemplate { Name = name }; }
        public static AxWorkflowTask CreateWorkflowTask(string name) { RequireName(name); return new AxWorkflowTask { Name = name }; }
        public static AxWorkflowAutomatedTask CreateWorkflowAutomatedTask(string name) { RequireName(name); return new AxWorkflowAutomatedTask { Name = name }; }
        public static AxWorkflowDueDateCalculationProvider CreateWorkflowDueDateCalculationProvider(string name) { RequireName(name); return new AxWorkflowDueDateCalculationProvider { Name = name }; }
        public static AxWorkflowHierarchyAssignmentProvider CreateWorkflowHierarchyAssignmentProvider(string name) { RequireName(name); return new AxWorkflowHierarchyAssignmentProvider { Name = name }; }
        public static AxWorkflowParticipantAssignmentProvider CreateWorkflowParticipantAssignmentProvider(string name) { RequireName(name); return new AxWorkflowParticipantAssignmentProvider { Name = name }; }
        public static AxWorkflowQueueAssignmentProvider CreateWorkflowQueueAssignmentProvider(string name) { RequireName(name); return new AxWorkflowQueueAssignmentProvider { Name = name }; }

        public static AxWorkflowApproval CreateWorkflowApproval(string name)
        {
            RequireName(name);
            var approval = new AxWorkflowApproval { Name = name };
            if (approval.Approve == null) approval.Approve = new AxWorkflowOutcome();
            approval.Approve.Name = "Approve";
            approval.Approve.Type = WorkflowElementOutcomeType.Complete;

            if (approval.Deny == null) approval.Deny = new AxWorkflowOutcome();
            approval.Deny.Name = "Deny";
            approval.Deny.Type = WorkflowElementOutcomeType.Deny;
            // As 89/116 standard approvals: Deny stays off unless asked for (it ends the workflow without a return path).
            approval.Deny.Enabled = NoYes.No;

            if (approval.Reject == null) approval.Reject = new AxWorkflowOutcome();
            approval.Reject.Name = "Reject";
            approval.Reject.Type = WorkflowElementOutcomeType.Return;

            if (approval.RequestChange == null) approval.RequestChange = new AxWorkflowOutcome();
            approval.RequestChange.Name = "RequestChange";
            approval.RequestChange.Type = WorkflowElementOutcomeType.RequestChange;

            return approval;
        }

        // ── Analytics & BI ──

        public static AxKPI CreateKPI(string name) { RequireName(name); return new AxKPI { Name = name }; }
        public static AxAggregateDimension CreateAggregateDimension(string name) { RequireName(name); return new AxAggregateDimension { Name = name }; }
        public static AxAggregateCalculatedMeasureTemplate CreateAggregateCalculatedMeasureTemplate(string name) { RequireName(name); return new AxAggregateCalculatedMeasureTemplate { Name = name }; }
        public static AxAggregateCalculatedMeasureTemplateOtherPeriod CreateAggregateCalculatedMeasureTemplateOtherPeriod(string name) { RequireName(name); return new AxAggregateCalculatedMeasureTemplateOtherPeriod { Name = name }; }

        public static AxAggregateMeasurement CreateAggregateMeasurement(string name)
        {
            RequireName(name);
            var measurement = new AxAggregateMeasurement { Name = name };
            measurement.MeasureGroups.Add(new AxMeasureGroup { Name = "MeasureGroup1" });
            return measurement;
        }

        // ── SSRS Reports & Style Templates ──

        public static AxReport CreateReport(string name)
        {
            RequireName(name);
            var report = new AxReport { Name = name };
            if (report.DefaultParameterGroup == null) report.DefaultParameterGroup = new AxReportParameterGroup();
            report.DefaultParameterGroup.Name = "Parameters";
            return report;
        }

        public static AxReportLayoutTemplate CreateReportLayoutTemplate(string name)
        {
            RequireName(name);
            var tmpl = new AxReportLayoutTemplate { Name = name };

            ApplyDefaultBorders(tmpl.BodySectionStyle?.BorderColor, tmpl.BodySectionStyle?.BorderStyle, tmpl.BodySectionStyle?.BorderWidth);
            ApplyDefaultBorders(tmpl.PageHeaderSectionStyle?.BorderColor, tmpl.PageHeaderSectionStyle?.BorderStyle, tmpl.PageHeaderSectionStyle?.BorderWidth);
            ApplyDefaultBorders(tmpl.FooterSectionStyle?.BorderColor, tmpl.FooterSectionStyle?.BorderStyle, tmpl.FooterSectionStyle?.BorderWidth);

            if (tmpl.HeaderTemplate != null)
            {
                if (tmpl.HeaderTemplate.CompanyName != null)
                {
                    tmpl.HeaderTemplate.CompanyName.Visible = true;
                    ConfigureTemplateItemStyle(tmpl.HeaderTemplate.CompanyName.Style, "8pt", "Bold", null);
                }
                if (tmpl.HeaderTemplate.ReportTitle != null)
                {
                    tmpl.HeaderTemplate.ReportTitle.Name = "ReportTitle";
                    tmpl.HeaderTemplate.ReportTitle.Visible = true;
                    ConfigureTemplateItemStyle(tmpl.HeaderTemplate.ReportTitle.Style, "14pt", "Bold", null);
                }
                if (tmpl.HeaderTemplate.DateTime != null)
                {
                    tmpl.HeaderTemplate.DateTime.Name = "DateTime";
                    tmpl.HeaderTemplate.DateTime.Visible = true;
                    ConfigureTemplateItemStyle(tmpl.HeaderTemplate.DateTime.Style, "8pt", "Bold", null);
                }
                if (tmpl.HeaderTemplate.PageNumber != null)
                {
                    tmpl.HeaderTemplate.PageNumber.Name = "PageNumber";
                    tmpl.HeaderTemplate.PageNumber.Visible = true;
                    ConfigureTemplateItemStyle(tmpl.HeaderTemplate.PageNumber.Style, "8pt", "Bold", null);
                }
                if (tmpl.HeaderTemplate.SeparatorLine != null)
                {
                    tmpl.HeaderTemplate.SeparatorLine.Visible = true;
                    if (tmpl.HeaderTemplate.SeparatorLine.LineStyle != null)
                        tmpl.HeaderTemplate.SeparatorLine.LineStyle.Color = "Black";
                }
            }

            if (tmpl.FooterTemplate != null)
            {
                if (tmpl.FooterTemplate.UserId != null)
                {
                    tmpl.FooterTemplate.UserId.Name = "UserId";
                    ConfigureTemplateItemStyle(tmpl.FooterTemplate.UserId.Style, "8pt", "Bold", null);
                }
                if (tmpl.FooterTemplate.DateTime != null)
                {
                    tmpl.FooterTemplate.DateTime.Name = "DateTime";
                    ConfigureTemplateItemStyle(tmpl.FooterTemplate.DateTime.Style, "8pt", "Bold", null);
                }
                if (tmpl.FooterTemplate.PageNumber != null)
                {
                    tmpl.FooterTemplate.PageNumber.Name = "PageNumber";
                    ConfigureTemplateItemStyle(tmpl.FooterTemplate.PageNumber.Style, "8pt", "Bold", null);
                }
                if (tmpl.FooterTemplate.SeparatorLine?.LineStyle != null)
                    tmpl.FooterTemplate.SeparatorLine.LineStyle.Color = "Black";
            }

            if (tmpl.ParameterRowStyle != null)
            {
                ConfigureTemplateItemStyle(tmpl.ParameterRowStyle.FieldCaptionStyle, "8pt", "Bold", "Italic");
                ConfigureTemplateItemStyle(tmpl.ParameterRowStyle.FieldValueStyle, "8pt", null, null);
            }

            return tmpl;
        }

        public static AxReportEmbeddedImage CreateReportEmbeddedImage(string name) { RequireName(name); return new AxReportEmbeddedImage { Name = name }; }
        public static AxReportExternalDataSource CreateReportExternalDataSource(string name) { RequireName(name); return new AxReportExternalDataSource { Name = name }; }
        public static AxReportListStyleTemplate CreateReportListStyleTemplate(string name) { RequireName(name); return new AxReportListStyleTemplate { Name = name }; }
        public static AxReportMatrixStyleTemplate CreateReportMatrixStyleTemplate(string name) { RequireName(name); return new AxReportMatrixStyleTemplate { Name = name }; }
        public static AxReportPieDoughnutChartStyleTemplate CreateReportPieDoughnutChartStyleTemplate(string name) { RequireName(name); return new AxReportPieDoughnutChartStyleTemplate { Name = name }; }
        public static AxReportTableStyleTemplate CreateReportTableStyleTemplate(string name) { RequireName(name); return new AxReportTableStyleTemplate { Name = name }; }
        public static AxReportXYChartStyleTemplate CreateReportXYChartStyleTemplate(string name) { RequireName(name); return new AxReportXYChartStyleTemplate { Name = name }; }

        // ── Resources, Macros, Events, References, Skills, Labels ──

        public static AxMacroDictionary CreateMacroDictionary(string name) { RequireName(name); return new AxMacroDictionary { Name = name }; }
        public static AxEventSubscription CreateEventSubscription(string name) { RequireName(name); return new AxEventSubscription { Name = name }; }
        public static AxReference CreateReference(string name) { RequireName(name); return new AxReference { Name = name }; }
        public static AxSkill CreateSkill(string name) { RequireName(name); return new AxSkill { Name = name }; }

        public static AxResource CreateResource(string name, IReadOnlyDictionary<string, string> properties = null)
        {
            RequireName(name);
            var res = new AxResource { Name = name };
            if (TryGet(properties, "Template", out string tmpl) && "PCFControlResource".Equals(tmpl, StringComparison.OrdinalIgnoreCase))
                res.TypeOfResource = ResourceType.PCFControl;
            return res;
        }

        public static AxLabelFile CreateLabelFile(string labelFileId, string language = "en-US")
        {
            RequireName(labelFileId);
            string lang = string.IsNullOrWhiteSpace(language) ? "en-US" : language.Trim();
            string expectedSuffix = "_" + lang;
            string cleanId = labelFileId.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase)
                ? labelFileId.Substring(0, labelFileId.Length - expectedSuffix.Length)
                : labelFileId;

            return new AxLabelFile
            {
                Name = cleanId + "_" + lang,
                LabelFileId = cleanId,
                Language = lang,
                LabelContentFileName = cleanId + "." + lang + ".label.txt"
            };
        }

        // ── Extensions (all 18) ──

        public static AxTableExtension CreateTableExtension(string name) { RequireName(name); return new AxTableExtension { Name = name }; }
        public static AxViewExtension CreateViewExtension(string name) { RequireName(name); return new AxViewExtension { Name = name }; }
        public static AxMapExtension CreateMapExtension(string name) { RequireName(name); return new AxMapExtension { Name = name }; }
        public static AxDataEntityViewExtension CreateDataEntityViewExtension(string name) { RequireName(name); return new AxDataEntityViewExtension { Name = name }; }
        public static AxQuerySimpleExtension CreateQuerySimpleExtension(string name) { RequireName(name); return new AxQuerySimpleExtension { Name = name }; }
        public static AxEdtExtension CreateEdtExtension(string name) { RequireName(name); return new AxEdtExtension { Name = name }; }
        public static AxEnumExtension CreateEnumExtension(string name) { RequireName(name); return new AxEnumExtension { Name = name }; }
        public static INamedObject CreateSkillExtension(string name)
        {
            RequireName(name);
            Type extType = typeof(AxSkill).Assembly.GetType("Microsoft.Dynamics.AX.Metadata.MetaModel.AxSkillExtension", throwOnError: false);
            if (extType == null)
                throw new NotSupportedException("AxSkillExtension is not supported by the installed D365FO platform version.");
            var instance = (INamedObject)Activator.CreateInstance(extType);
            instance.Name = name;
            return instance;
        }
        public static AxFormExtension CreateFormExtension(string name) { RequireName(name); return new AxFormExtension { Name = name }; }
        public static AxMenuExtension CreateMenuExtension(string name) { RequireName(name); return new AxMenuExtension { Name = name }; }
        public static AxMenuItemDisplayExtension CreateMenuItemDisplayExtension(string name) { RequireName(name); return new AxMenuItemDisplayExtension { Name = name }; }
        public static AxMenuItemActionExtension CreateMenuItemActionExtension(string name) { RequireName(name); return new AxMenuItemActionExtension { Name = name }; }
        public static AxMenuItemOutputExtension CreateMenuItemOutputExtension(string name) { RequireName(name); return new AxMenuItemOutputExtension { Name = name }; }
        public static AxSecurityDutyExtension CreateSecurityDutyExtension(string name) { RequireName(name); return new AxSecurityDutyExtension { Name = name }; }
        public static AxSecurityRoleExtension CreateSecurityRoleExtension(string name) { RequireName(name); return new AxSecurityRoleExtension { Name = name }; }
        public static AxWorkflowTemplateExtension CreateWorkflowTemplateExtension(string name) { RequireName(name); return new AxWorkflowTemplateExtension { Name = name }; }
        public static AxWorkflowApprovalExtension CreateWorkflowApprovalExtension(string name) { RequireName(name); return new AxWorkflowApprovalExtension { Name = name }; }
        public static AxWorkflowTaskExtension CreateWorkflowTaskExtension(string name) { RequireName(name); return new AxWorkflowTaskExtension { Name = name }; }

        // ── Universal Factory & Typed IElementTemplate<TAx> Adapter ──

        public static IElementTemplate<TAx> ForType<TAx>(string objectType = null) where TAx : class
        {
            string key = string.IsNullOrWhiteSpace(objectType) ? typeof(TAx).Name : objectType;
            return new DelegateElementTemplate<TAx>((name, props) => (TAx)CreateDefault(key, name, props));
        }

        public static object CreateDefault(string objectType, string name, IReadOnlyDictionary<string, string> properties = null)
        {
            if (string.IsNullOrWhiteSpace(objectType))
                throw new ArgumentNullException(nameof(objectType));
            RequireName(name);

            switch (objectType.Trim())
            {
                case "AxClass": return CreateClassFromProperties(name, properties);
                case "AxTable": return CreateTable(name);
                case "AxView": return CreateView(name);
                case "AxMap": return CreateMap(name);
                case "AxDataEntityView": return CreateDataEntityView(name);
                case "AxCompositeDataEntityView": return CreateCompositeDataEntityView(name);
                case "AxAggregateDataEntity": return CreateAggregateDataEntity(name);
                case "AxQuery": return CreateQuery(name, properties);
                case "AxQuerySimple": return CreateQuerySimple(name);
                case "AxQueryComposite": return CreateQueryComposite(name);
                case "AxTableCollection": return CreateTableCollection(name);
                case "AxEnum": return CreateEnum(name);
                case "AxEdt": return CreateEdt(name, properties);
                case "AxEdtString": return CreateEdtString(name);
                case "AxEdtInt": return CreateEdtInt(name);
                case "AxEdtInt64": return CreateEdtInt64(name);
                case "AxEdtReal": return CreateEdtReal(name);
                case "AxEdtEnum": return CreateEdtEnum(name);
                case "AxEdtDate": return CreateEdtDate(name);
                case "AxEdtUtcDateTime": return CreateEdtUtcDateTime(name);
                case "AxEdtTime": return CreateEdtTime(name);
                case "AxEdtGuid": return CreateEdtGuid(name);
                case "AxEdtContainer": return CreateEdtContainer(name);
                case "AxForm": return CreateForm(name);
                case "AxFormPart": return CreateFormPart(name);
                case "AxInfoPart": return CreateInfoPart(name);
                case "AxPartCue": return CreatePartCue(name);
                case "AxPartCueGroup": return CreatePartCueGroup(name);
                case "AxMenu": return CreateMenu(name);
                case "AxMenuItemDisplay": return CreateMenuItemDisplay(name);
                case "AxMenuItemAction": return CreateMenuItemAction(name);
                case "AxMenuItemOutput": return CreateMenuItemOutput(name);
                case "AxTile": return CreateTile(name);
                case "AxSecurityPrivilege": return CreateSecurityPrivilege(name);
                case "AxSecurityDuty": return CreateSecurityDuty(name);
                case "AxSecurityRole": return CreateSecurityRole(name);
                case "AxSecurityPolicy": return CreateSecurityPolicy(name);
                case "AxSecurityDirectAccessPermission": return CreateSecurityDirectAccessPermission(name);
                case "AxConfigurationKey": return CreateConfigurationKey(name);
                case "AxConfigurationKeyGroup": return CreateConfigurationKeyGroup(name);
                case "AxLicenseCode": return CreateLicenseCode(name);
                case "AxService": return CreateService(name);
                case "AxServiceGroup": return CreateServiceGroup(name);
                case "AxWorkflowCategory": return CreateWorkflowCategory(name);
                case "AxWorkflowTemplate": return CreateWorkflowTemplate(name);
                case "AxWorkflowApproval": return CreateWorkflowApproval(name);
                case "AxWorkflowTask": return CreateWorkflowTask(name);
                case "AxWorkflowAutomatedTask": return CreateWorkflowAutomatedTask(name);
                case "AxWorkflowDueDateCalculationProvider": return CreateWorkflowDueDateCalculationProvider(name);
                case "AxWorkflowHierarchyAssignmentProvider": return CreateWorkflowHierarchyAssignmentProvider(name);
                case "AxWorkflowParticipantAssignmentProvider": return CreateWorkflowParticipantAssignmentProvider(name);
                case "AxWorkflowQueueAssignmentProvider": return CreateWorkflowQueueAssignmentProvider(name);
                case "AxKPI": return CreateKPI(name);
                case "AxAggregateMeasurement": return CreateAggregateMeasurement(name);
                case "AxAggregateDimension": return CreateAggregateDimension(name);
                case "AxAggregateCalculatedMeasureTemplate": return CreateAggregateCalculatedMeasureTemplate(name);
                case "AxAggregateCalculatedMeasureTemplateOtherPeriod": return CreateAggregateCalculatedMeasureTemplateOtherPeriod(name);
                case "AxReport": return CreateReport(name);
                case "AxReportLayoutTemplate": return CreateReportLayoutTemplate(name);
                case "AxReportEmbeddedImage": return CreateReportEmbeddedImage(name);
                case "AxReportExternalDataSource": return CreateReportExternalDataSource(name);
                case "AxReportListStyleTemplate": return CreateReportListStyleTemplate(name);
                case "AxReportMatrixStyleTemplate": return CreateReportMatrixStyleTemplate(name);
                case "AxReportPieDoughnutChartStyleTemplate": return CreateReportPieDoughnutChartStyleTemplate(name);
                case "AxReportTableStyleTemplate": return CreateReportTableStyleTemplate(name);
                case "AxReportXYChartStyleTemplate": return CreateReportXYChartStyleTemplate(name);
                case "AxMacroDictionary": return CreateMacroDictionary(name);
                case "AxEventSubscription": return CreateEventSubscription(name);
                case "AxResource": return CreateResource(name, properties);
                case "AxReference": return CreateReference(name);
                case "AxSkill": return CreateSkill(name);
                case "AxLabelFile":
                    string lang = null;
                    if (!TryGet(properties, "Language", out lang))
                        TryGet(properties, "Languages", out lang);
                    if (!string.IsNullOrWhiteSpace(lang) && lang.Contains(","))
                        lang = lang.Split(',')[0].Trim();
                    return CreateLabelFile(name, lang);
                case "AxTableExtension": return CreateTableExtension(name);
                case "AxViewExtension": return CreateViewExtension(name);
                case "AxMapExtension": return CreateMapExtension(name);
                case "AxDataEntityViewExtension": return CreateDataEntityViewExtension(name);
                case "AxQuerySimpleExtension": return CreateQuerySimpleExtension(name);
                case "AxEdtExtension": return CreateEdtExtension(name);
                case "AxEnumExtension": return CreateEnumExtension(name);
                case "AxSkillExtension": return CreateSkillExtension(name);
                case "AxFormExtension": return CreateFormExtension(name);
                case "AxMenuExtension": return CreateMenuExtension(name);
                case "AxMenuItemDisplayExtension": return CreateMenuItemDisplayExtension(name);
                case "AxMenuItemActionExtension": return CreateMenuItemActionExtension(name);
                case "AxMenuItemOutputExtension": return CreateMenuItemOutputExtension(name);
                case "AxSecurityDutyExtension": return CreateSecurityDutyExtension(name);
                case "AxSecurityRoleExtension": return CreateSecurityRoleExtension(name);
                case "AxWorkflowTemplateExtension": return CreateWorkflowTemplateExtension(name);
                case "AxWorkflowApprovalExtension": return CreateWorkflowApprovalExtension(name);
                case "AxWorkflowTaskExtension": return CreateWorkflowTaskExtension(name);
                default:
                    throw new ArgumentException("Unsupported objectType '" + objectType + "' in VsTemplateDefaults.");
            }
        }

        private static void RequireName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Element name is required.", nameof(name));
        }

        private static bool TryGet(IReadOnlyDictionary<string, string> props, string key, out string value)
        {
            value = null;
            if (props == null) return false;
            if (props.TryGetValue(key, out value)) return true;
            foreach (var kv in props)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        private static void ApplyDefaultBorders(AxReportBorderColor color, AxReportBorderStyle style, AxReportBorderWidth width)
        {
            if (color != null) color.Default = "Black";
            if (style != null) style.Default = "None";
            if (width != null) width.Default = "1pt";
        }

        private static void ConfigureTemplateItemStyle(AxReportCellStyle style, string fontSize, string fontWeight, string fontStyle)
        {
            if (style == null) return;
            ApplyDefaultBorders(style.BorderColor, style.BorderStyle, style.BorderWidth);
            if (style.Font != null)
            {
                if (fontSize != null) style.Font.FontSize = fontSize;
                if (fontWeight != null) style.Font.FontWeight = fontWeight;
                if (fontStyle != null) style.Font.FontStyle = fontStyle;
            }
        }
    }
}
