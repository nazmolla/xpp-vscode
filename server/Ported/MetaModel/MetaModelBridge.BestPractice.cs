using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;
using UiForms = XppVsCode.Server.ElementTypes.Handlers.UserInterface.FormAuthoringSupport;

namespace XppVsCode.Server.MetaModel
{
    // Best-practice warnings after a create or update: what the agent should fix or justify (they never block a save).
    // Only cheap checks on the saved object itself: labels, EDTs, keys and indexes, caching, privileges for menu items,
    // extension class naming.
    public sealed partial class MetaModelBridge
    {
        private static readonly string[] TextProperties = { "Label", "HelpText", "Caption", "Text", "DeveloperDocumentation" };

        public string BestPracticeReport(string objectType, string objectName)
        {
            var warnings = new List<string>();
            try
            {
                object obj = ReadViaMetadataProvider(objectType, objectName, out _);
                if (obj == null) return "";
                switch (obj)
                {
                    case AxTable table:
                        CheckTable(table, warnings);
                        break;
                    case AxTableExtension ext:
                        CheckFields(ext.Fields, objectName, warnings);
                        CheckLiteralTexts(ext.FieldGroups, "field group", warnings);
                        break;
                    case AxEdt edt:
                        if (string.IsNullOrEmpty(edt.Label) && string.IsNullOrEmpty(edt.Extends)) warnings.Add("EDT " + edt.Name + " has no label.");
                        CheckLiteral(edt, "EDT " + edt.Name, warnings);
                        break;
                    case AxEnum enm:
                        if (string.IsNullOrEmpty(enm.Label)) warnings.Add("Enum " + enm.Name + " has no label.");
                        CheckLiteral(enm, "Enum " + enm.Name, warnings);
                        foreach (var v in enm.EnumValues)
                        {
                            if (string.IsNullOrEmpty(v.Label)) warnings.Add("Enum value " + enm.Name + "::" + v.Name + " has no label.");
                            CheckLiteral(v, "Enum value " + enm.Name + "::" + v.Name, warnings);
                        }
                        break;
                    case AxEnumExtension enumExt:
                        foreach (var v in enumExt.EnumValues)
                        {
                            if (string.IsNullOrEmpty(v.Label)) warnings.Add("Enum value " + v.Name + " has no label.");
                            CheckLiteral(v, "Enum value " + v.Name, warnings);
                        }
                        break;
                    case AxMenuItem item:
                        if (string.IsNullOrEmpty(item.Label)) warnings.Add("Menu item " + item.Name + " has no label.");
                        CheckLiteral(item, "Menu item " + item.Name, warnings);
                        if (!PrivilegeGrants(objectType, objectName))
                            warnings.Add("No privilege in model " + ModelOf(objectType, objectName) + " grants menu item " + item.Name
                                + "; users without a privilege cannot open it (add it as an entry point of a privilege, and the privilege to a duty or role; ignore this if that is the next step of your plan).");
                        break;
                    case AxMenu menu:
                        if (string.IsNullOrEmpty(menu.Label)) warnings.Add("Menu " + menu.Name + " has no label.");
                        CheckLiteral(menu, "Menu " + menu.Name, warnings);
                        CheckMenuElements(menu.Elements, warnings);
                        break;
                    case AxMenuExtension menuExt:
                        CheckMenuElements(menuExt.Elements.Select(e => e.MenuElement), warnings);
                        CheckLiteralModifications(menuExt.PropertyModifications, "Menu extension " + menuExt.Name, warnings);
                        if (menuExt.PropertyModifications.Any(m => string.Equals(m.Name, "Label", StringComparison.OrdinalIgnoreCase)))
                            warnings.Add("Menu extension " + menuExt.Name + " relabels the standard menu " + menuExt.Name.Split('.')[0]
                                + " for every user (no standard menu extension changes properties); add your items or submenus instead.");
                        break;
                    case AxTile tile:
                        if (string.IsNullOrEmpty(tile.Label)) warnings.Add("Tile " + tile.Name + " has no label.");
                        CheckLiteral(tile, "Tile " + tile.Name, warnings);
                        break;
                    case AxMenuItemExtension itemExt:
                        CheckLiteralModifications(itemExt.PropertyModifications, "Menu item extension " + itemExt.Name, warnings);
                        break;
                    case AxSecurityPrivilege privilege:
                        if (string.IsNullOrEmpty(privilege.Label)) warnings.Add("Privilege " + privilege.Name + " has no label.");
                        CheckLiteral(privilege, "Privilege " + privilege.Name, warnings);
                        break;
                    case AxSecurityDuty duty:
                        if (string.IsNullOrEmpty(duty.Label)) warnings.Add("Duty " + duty.Name + " has no label.");
                        CheckLiteral(duty, "Duty " + duty.Name, warnings);
                        break;
                    case AxSecurityRole role:
                        if (string.IsNullOrEmpty(role.Label)) warnings.Add("Role " + role.Name + " has no label.");
                        CheckLiteral(role, "Role " + role.Name, warnings);
                        break;
                    case AxFormExtension formExt:
                        foreach (var c in formExt.Controls.Where(c => c.FormControl != null))
                            CheckControlTexts(c.FormControl, warnings);
                        CheckFormExtensionColumns(formExt, warnings);
                        break;
                    case AxForm form:
                        CheckForm(form, warnings);
                        break;
                    case AxFormPart formPart:
                        CheckLiteral(formPart, "Form part " + formPart.Name, warnings);
                        CheckPartForm("Form part " + formPart.Name, formPart.Form, warnings);
                        break;
                    case AxInfoPart infoPart:
                        CheckLiteral(infoPart, "Info part " + infoPart.Name, warnings);
                        CheckLiteralTexts(infoPart.LayoutGroups, "info part group", warnings);
                        break;
                    case AxPartCue cue:
                        CheckLiteral(cue, "Cue " + cue.Name, warnings);
                        break;
                    case AxPartCueGroup cueGroup:
                        CheckLiteral(cueGroup, "Cue group " + cueGroup.Name, warnings);
                        break;
                    case AxClass cls:
                        CheckExtensionClass(cls, warnings);
                        CheckClassDesign(cls, warnings);
                        break;
                }
            }
            catch (Exception ex)
            {
                BridgeLogStatic("best-practice check of " + objectType + " " + objectName + " failed: " + ex.Message);
            }
            return warnings.Count == 0 ? ""
                : "\nBest-practice warnings (fix them, or say in your summary why they stay):\n  - " + string.Join("\n  - ", warnings.Distinct());
        }

        private void CheckTable(AxTable table, List<string> warnings)
        {
            CheckFields(table.Fields, table.Name, warnings);
            CheckLiteral(table, "Table " + table.Name, warnings);
            if (string.IsNullOrEmpty(table.Label)) warnings.Add("Table " + table.Name + " has no label.");
            bool temporary = table.TableType.ToString() != "Regular";
            // Staging tables (data entities) are not cached and have empty Auto groups: 4,639 of 4,653 standard ones use CacheLookup None.
            bool staging = table.TableGroup.ToString() == "Staging";
            if (!temporary)
            {
                if (string.IsNullOrEmpty(table.PrimaryIndex))
                    warnings.Add("Table " + table.Name + " has no PrimaryIndex: add a unique index on its natural key (AlternateKey = Yes) and set it as PrimaryIndex (or SurrogateKey).");
                if (!table.Indexes.Any(i => i.AllowDuplicates.ToString() == "No" && i.AlternateKey.ToString() == "Yes"))
                    warnings.Add("Table " + table.Name + " has no alternate key: add a unique index on its natural key (AllowDuplicates = No, AlternateKey = Yes), "
                        + "and use it as ReplacementKey (and PrimaryIndex / ClusteredIndex where it fits).");
                if (string.IsNullOrEmpty(table.ClusteredIndex))
                    warnings.Add("Table " + table.Name + " has no ClusteredIndex: set it (usually the primary index).");
                if (table.CacheLookup.ToString() == "None" && !staging)
                    warnings.Add("Table " + table.Name + " has CacheLookup None: use Found (or EntireTable for parameter/small setup tables, FoundAndEmpty for lookups that often miss).");
                if (table.TableGroup.ToString() == "Miscellaneous")
                    warnings.Add("Table " + table.Name + " has TableGroup Miscellaneous: set the group that matches its role (Parameter, Group, Main, Transaction, WorksheetHeader, ...).");
            }
            foreach (string group in new[] { "AutoIdentification", "AutoLookup" })
            {
                var g = table.FieldGroups.FirstOrDefault(x => string.Equals(x.Name, group, StringComparison.OrdinalIgnoreCase));
                if (!temporary && !staging && (g == null || g.Fields.Count == 0))
                    warnings.Add("Table " + table.Name + ": field group " + group + " is empty (it drives lookups and identification).");
            }
            CheckLiteralTexts(table.FieldGroups, "field group", warnings);
        }

        private void CheckFields(IEnumerable<AxTableField> fields, string owner, List<string> warnings)
        {
            foreach (var f in fields ?? Enumerable.Empty<AxTableField>())
            {
                string edt = f.GetType().GetProperty("ExtendedDataType")?.GetValue(f) as string;
                string enumType = (f as AxTableFieldEnum)?.EnumType;
                if (string.IsNullOrEmpty(edt) && string.IsNullOrEmpty(enumType))
                    warnings.Add("Field " + owner + "." + f.Name + " has no EDT" + (f is AxTableFieldEnum ? " or enum type" : "")
                        + ": use an EDT (or enum) so label, size and relations come from the type.");
                else if (string.IsNullOrEmpty(f.Label) && !string.IsNullOrEmpty(edt) && !EdtHasLabel(edt) && !(enumType != null && EnumHasLabel(enumType)))
                    warnings.Add("Field " + owner + "." + f.Name + " has no label and its EDT " + edt + " has none either.");
                else if (string.IsNullOrEmpty(f.Label) && string.IsNullOrEmpty(edt) && !string.IsNullOrEmpty(enumType) && !EnumHasLabel(enumType))
                    warnings.Add("Field " + owner + "." + f.Name + " has no label and its enum " + enumType + " has none either.");
                CheckLiteral(f, "Field " + owner + "." + f.Name, warnings);
            }
        }

        // An enum field without its own label shows the enum's label.
        private bool EnumHasLabel(string enumName)
        {
            var en = ReadViaMetadataProvider("AxEnum", enumName, out _) as AxEnum;
            return en == null || !string.IsNullOrEmpty(en.Label);
        }

        private bool EdtHasLabel(string edtName)
        {
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(edtName); depth++)
            {
                var edt = ReadViaMetadataProvider("AxEdt", edtName, out _) as AxEdt;
                if (edt == null) return true;   // unknown EDT: reported elsewhere
                if (!string.IsNullOrEmpty(edt.Label)) return true;
                edtName = edt.Extends;
            }
            return false;
        }

        private static void CheckLiteral(object node, string what, List<string> warnings)
        {
            foreach (string prop in TextProperties)
            {
                string value = node?.GetType().GetProperty(prop)?.GetValue(node) as string;
                if (!string.IsNullOrWhiteSpace(value) && !value.StartsWith("@", StringComparison.Ordinal) && prop != "DeveloperDocumentation")
                    warnings.Add(what + ": " + prop + " is literal text '" + value + "'; use a label (@File:Id) so it can be translated.");
            }
        }

        private static void CheckLiteralTexts(IEnumerable items, string kind, List<string> warnings)
        {
            foreach (object item in items ?? new object[0])
                CheckLiteral(item, kind + " " + (item?.GetType().GetProperty("Name")?.GetValue(item) as string), warnings);
        }

        private static void CheckMenuElements(IEnumerable<AxMenuElement> elements, List<string> warnings)
        {
            foreach (var element in elements ?? Enumerable.Empty<AxMenuElement>())
            {
                if (!(element is AxMenuElementSubMenu sub)) continue;
                if (string.IsNullOrEmpty(sub.Label)) warnings.Add("Submenu " + sub.Name + " has no label.");
                CheckLiteral(sub, "Submenu " + sub.Name, warnings);
                CheckMenuElements(sub.Elements, warnings);
            }
        }

        private static void CheckLiteralModifications(IEnumerable<AxPropertyModification> modifications, string what, List<string> warnings)
        {
            foreach (var mod in modifications ?? Enumerable.Empty<AxPropertyModification>())
                if (mod != null && Array.IndexOf(TextProperties, mod.Name) >= 0 && mod.Name != "DeveloperDocumentation"
                    && !string.IsNullOrWhiteSpace(mod.Value) && !mod.Value.StartsWith("@", StringComparison.Ordinal))
                    warnings.Add(what + ": " + mod.Name + " is literal text '" + mod.Value + "'; use a label (@File:Id) so it can be translated.");
        }

        private static void CheckControlTexts(AxFormControl control, List<string> warnings)
        {
            CheckLiteral(control, "Control " + control.Name, warnings);
            // 17,288 of 17,908 standard MenuFunctionButtons name their menu item; the rest set it in code.
            if (control is AxFormMenuFunctionButtonControl button && string.IsNullOrEmpty(button.MenuItemName))
                warnings.Add("Control " + control.Name + " (MenuFunctionButton) has no MenuItemName: it does nothing unless code sets it. Set MenuItemName and MenuItemType.");
            foreach (var child in FormExtensionMerger.ChildrenOf(control))
                CheckControlTexts(child, warnings);
        }

        private void CheckForm(AxForm form, List<string> warnings)
        {
            if (form.Design != null) CheckLiteral(form.Design, "Form " + form.Name + " design", warnings);
            foreach (var c in form.Design?.Controls ?? new Microsoft.Dynamics.AX.Metadata.Core.Collections.KeyedObjectCollection<AxFormControl>())
                CheckControlTexts(c, warnings);

            var tables = form.DataSources.Where(d => !string.IsNullOrEmpty(d.Name)).GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Table, StringComparer.OrdinalIgnoreCase);
            foreach (var ds in form.DataSources.Where(d => !string.IsNullOrEmpty(d.JoinSource) && d.DataSourceLinks.Count == 0))
                if (tables.TryGetValue(ds.JoinSource, out string parentTable)
                    && !_queryJoins.TablesRelated(MetadataProvider, ds.Table, parentTable))
                    warnings.Add("Data source " + ds.Name + " (" + ds.Table + ") joins " + ds.JoinSource + " (" + parentTable + "), but neither table has a relation to the other: "
                        + "the join cannot be built at run time. Join through a table with a relation, or add the relation to your table.");

            bool hasData = form.DataSources.Count > 0;
            foreach (var part in form.Parts)
            {
                var item = ReadViaMetadataProvider("AxMenuItemDisplay", part.MenuItemName, out _) as AxMenuItemDisplay;
                if (item != null && item.ObjectType.ToString() == "Form")
                    CheckPartForm("Part " + part.Name, string.IsNullOrEmpty(item.Object) ? item.Name : item.Object, warnings);
                if (hasData && string.IsNullOrEmpty(part.DataSource))
                    warnings.Add("Part " + part.Name + " has no DataSource, so it does not follow the selected record (standard: DataSource set on 697 of 716 part references). Set DataSource (and DataSourceRelation when the tables have several relations).");
            }
        }

        /// <summary>A part shows a part form: FormPart* or Custom pattern (0 of 711 standard part references open another kind of form).</summary>
        private void CheckPartForm(string what, string formName, List<string> warnings)
        {
            if (string.IsNullOrEmpty(formName)) return;
            var target = ReadViaMetadataProvider("AxForm", formName, out _) as AxForm;
            string pattern = target?.Design?.Pattern ?? "";
            if (target == null || pattern.StartsWith("FormPart", StringComparison.OrdinalIgnoreCase) || string.Equals(pattern, "Custom", StringComparison.OrdinalIgnoreCase)) return;
            warnings.Add(what + " opens form " + formName + " (pattern " + (pattern.Length == 0 ? "none" : pattern) + "), which is not a part form: a FactBox shows a form with a "
                + "FormPartFactboxCard or FormPartFactboxGrid pattern (xpp_apply_form_pattern) that has a data source linked to the host form's record.");
        }

        /// <summary>A grid column an extension adds for a field the form already shows in that grid duplicates it.</summary>
        private void CheckFormExtensionColumns(AxFormExtension ext, List<string> warnings)
        {
            string baseName = ext.Name.Split('.')[0];
            var form = ReadViaMetadataProvider("AxForm", baseName, out _) as AxForm;
            if (form?.Design == null) return;
            var shown = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Index(AxFormControl c, string container)
            {
                string ds = c.GetType().GetProperty("DataSource")?.GetValue(c) as string;
                string field = c.GetType().GetProperty("DataField")?.GetValue(c) as string;
                if (!string.IsNullOrEmpty(field)) shown[container + "|" + ds + "|" + field] = c.Name;
                foreach (var child in FormExtensionMerger.ChildrenOf(c)) Index(child, c is AxFormGridControl ? c.Name : container);
            }
            foreach (var c in form.Design.Controls) Index(c, "");
            foreach (var top in ext.Controls.Where(c => c.FormControl != null))
            {
                string ds = top.FormControl.GetType().GetProperty("DataSource")?.GetValue(top.FormControl) as string;
                string field = top.FormControl.GetType().GetProperty("DataField")?.GetValue(top.FormControl) as string;
                if (!string.IsNullOrEmpty(field) && shown.TryGetValue(top.Parent + "|" + ds + "|" + field, out string existing))
                    warnings.Add("Control " + top.FormControl.Name + " shows " + ds + "." + field + ", which " + top.Parent + " already shows as " + existing
                        + ": the column appears twice. Remove it, or make the existing control visible (controlModifications) if it is hidden.");
            }
        }

        private static readonly Regex ExtensionOfPattern = new Regex(@"\[\s*ExtensionOf\s*\(", RegexOptions.IgnoreCase);

        private const int MaxWorkingMethods = 15;

        // Boilerplate that says nothing about a class's responsibilities.
        private static readonly Regex BoilerplateMethod = new Regex(
            @"^(classDeclaration|new|construct\w*|main|parm\w*|pack|unpack|description|caption|canGoBatch|canRunInNewSession|isRetryable|defaultCaption|newFrom\w*|init)$",
            RegexOptions.IgnoreCase);

        // Standard engines that each do one kind of posting or document update.
        private static readonly Regex PostingEngine = new Regex(
            @"\b(\w+FormLetter|LedgerJournalCheckPost|AssetProposal|AssetJournal|InventMovement|InventUpd_\w+|\w+MassTermination|\w+Posting\w*|\w+CheckPost)\b");

        /// <summary>
        /// A class that does several jobs (validation, several posting steps, lookups) cannot be reused by other processes and
        /// changes for unrelated reasons. Extension (CoC) classes, data contracts and tests are not checked.
        /// </summary>
        private static void CheckClassDesign(AxClass cls, List<string> warnings)
        {
            string declaration = cls.Declaration ?? "";
            if (ExtensionOfPattern.IsMatch(declaration) || declaration.Contains("[DataContract")
                || Regex.IsMatch(declaration, @"\bextends\s+(SysTestCase|BusinessEventsContract)\b")) return;

            var working = cls.Methods.Where(m => !BoilerplateMethod.IsMatch(m.Name ?? "")).ToList();
            var validation = working.Where(m => Regex.IsMatch(m.Name ?? "", @"^(validate|check)", RegexOptions.IgnoreCase)).Select(m => m.Name).ToList();
            var engines = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in working)
                foreach (Match hit in PostingEngine.Matches(m.Source ?? ""))
                    engines.Add(hit.Groups[1].Value);
            var finders = working.Where(m => Regex.IsMatch(m.Source ?? "", @"^\s*(///.*\n\s*)*public\s+static\s+\w+\s+(find|exist|is|count|active)\w*\s*\(", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                .Select(m => m.Name).ToList();

            var jobs = new List<string>();
            if (validation.Count > 0) jobs.Add("validation (" + string.Join(", ", validation.Take(3)) + ")");
            if (engines.Count > 0) jobs.Add("posting with " + string.Join(", ", engines));
            if (finders.Count >= 3) jobs.Add("lookups (" + string.Join(", ", finders.Take(3)) + (finders.Count > 3 ? ", ..." : "") + ")");
            bool mixed = (validation.Count > 0 && engines.Count > 0) || engines.Count >= 3;

            if (working.Count <= MaxWorkingMethods && !mixed) return;
            warnings.Add("Class " + cls.Name + " has " + working.Count + " methods"
                + (jobs.Count > 0 ? " and does several jobs: " + string.Join("; ", jobs) : "")
                + ". Split it by responsibility so each part can be reused by other processes and tested alone: a validator class, "
                + "one service class per posting step (its own parameters, no dependency on this process), shared lookups on the table "
                + "or a helper, and an orchestrator that only sequences them and handles status and errors. Follow how standard code "
                + "splits the same work (xpp_find_examples).");
        }

        private static void CheckExtensionClass(AxClass cls, List<string> warnings)
        {
            string declaration = cls.Declaration ?? "";
            if (!ExtensionOfPattern.IsMatch(declaration)) return;
            if (!cls.Name.EndsWith("_Extension", StringComparison.OrdinalIgnoreCase))
                warnings.Add("Class " + cls.Name + " is a Chain of Command extension: its name must end with _Extension (e.g. " + cls.Name + "_Extension).");
            if (!Regex.IsMatch(declaration, @"\bfinal\b"))
                warnings.Add("Class " + cls.Name + " is a Chain of Command extension: declare it final.");
        }

        /// <summary>Whether a privilege of the menu item's model has it as an entry point (scans that model's privilege files).</summary>
        private bool PrivilegeGrants(string objectType, string itemName)
        {
            try
            {
                string model = ModelOf(objectType, itemName);
                var config = DynamicsConfigurationReader.ReadActiveConfiguration();
                foreach (string root in new[] { config.CustomMetadataFolder }.Concat(config.ReferenceMetadataFolders)
                             .Where(r => !string.IsNullOrEmpty(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (string package in Directory.GetDirectories(root))
                    {
                        string dir = Path.Combine(package, model ?? "", "AxSecurityPrivilege");
                        if (!Directory.Exists(dir)) continue;
                        string needle = "<ObjectName>" + itemName + "</ObjectName>";
                        if (Directory.EnumerateFiles(dir, "*.xml").Any(f => File.ReadAllText(f).IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0))
                            return true;
                    }
            }
            catch { return true; }
            return false;
        }
    }
}
