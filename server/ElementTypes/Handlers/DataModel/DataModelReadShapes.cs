using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Dynamics.AX.Metadata.Core.MetaModel;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.DataModel
{
    /// <summary>Query data sources and data entity parts in the shape xpp_create_object / xpp_update_object take them.</summary>
    public interface IDataModelReadShapes
    {
        List<Dictionary<string, object>> QueryDataSourcesForRead(AxQuerySimple query);
        Dictionary<string, object> DataSourceForRead(AxQuerySimpleDataSource ds, string parent);
        List<Dictionary<string, object>> EntityFieldsForRead(IEnumerable<AxDataEntityViewField> fields);
        List<Dictionary<string, object>> EntityKeysForRead(IEnumerable<AxDataEntityViewKey> keys);
        List<Dictionary<string, object>> EntityRelationsForRead(IEnumerable<AxDataEntityViewRelation> relations);
        List<Dictionary<string, object>> EntityRangesForRead(IEnumerable<AxDataEntityViewRange> ranges);
        List<Dictionary<string, object>> ViewFieldsForRead(IEnumerable<AxViewField> fields);
        List<Dictionary<string, object>> ViewRelationsForRead(IEnumerable<AxViewRelation> relations);
    }

    public sealed class DataModelReadShapes : IDataModelReadShapes
    {
        private readonly IReadOutputWriter _output;

        public DataModelReadShapes(IReadOutputWriter output)
        {
            _output = output ?? throw new ArgumentNullException(nameof(output));
        }

        /// <summary>
        /// Query data sources in the shape <c>dataSources</c> takes: nested <c>dataSources</c>, and <c>relations</c> as the
        /// explicit links when the data source has them (else true/false for UseRelations).
        /// </summary>
        public List<Dictionary<string, object>> QueryDataSourcesForRead(AxQuerySimple query)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var ds in query?.DataSources ?? Enumerable.Empty<AxQuerySimpleRootDataSource>())
                if (ds != null) list.Add(DataSourceForRead(ds, null));
            return list;
        }

        public Dictionary<string, object> DataSourceForRead(AxQuerySimpleDataSource ds, string parent)
        {
            var d = new Dictionary<string, object> { ["name"] = ds.Name ?? "" };
            if (!string.IsNullOrEmpty(ds.Table)) d["table"] = ds.Table;
            if (!string.IsNullOrEmpty(parent)) d["parentDataSource"] = parent;
            var embedded = ds as AxQuerySimpleEmbeddedDataSource;
            if (embedded != null) d["joinMode"] = embedded.JoinMode.ToString();
            d["dynamicFields"] = ds.DynamicFields == QueryFieldListDynamic.Yes;
            if (ds.Fields != null && ds.Fields.Count > 0)
                d["fields"] = ds.Fields.Where(f => f != null && !string.IsNullOrEmpty(f.Field ?? f.Name)).Select(f => (object)(f.Field ?? f.Name)).ToList();
            if (embedded != null)
            {
                if (embedded.Relations != null && embedded.Relations.Count > 0)
                {
                    d["relations"] = embedded.Relations.Where(r => r != null).Select(r =>
                    {
                        var rd = new Dictionary<string, object> { ["name"] = r.Name };
                        if (!string.IsNullOrEmpty(r.JoinDataSource)) rd["joinDataSource"] = r.JoinDataSource;
                        if (!string.IsNullOrEmpty(r.JoinRelationName)) rd["joinRelationName"] = r.JoinRelationName;
                        if (!string.IsNullOrEmpty(r.Field)) rd["field"] = r.Field;
                        if (!string.IsNullOrEmpty(r.RelatedField)) rd["relatedField"] = r.RelatedField;
                        return rd;
                    }).ToList();
                    if (embedded.UseRelations == NoYes.Yes) d["useRelations"] = true;
                }
                else
                {
                    d["relations"] = embedded.UseRelations == NoYes.Yes;
                }
            }
            d["firstOnly"] = ds.FirstOnly == NoYes.Yes;
            if (ds.Ranges != null && ds.Ranges.Count > 0)
            {
                d["ranges"] = ds.Ranges.Where(r => r != null).Select(r =>
                {
                    var rd = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(r.Name)) rd["name"] = r.Name;
                    if (!string.IsNullOrEmpty(r.Field)) rd["field"] = r.Field;
                    if (!string.IsNullOrEmpty(r.Value)) rd["value"] = r.Value;
                    return rd;
                }).ToList();
            }
            if (ds.DataSources != null && ds.DataSources.Count > 0)
                d["dataSources"] = ds.DataSources.Where(c => c != null).Select(c => DataSourceForRead(c, ds.Name)).ToList();
            return d;
        }

        public List<Dictionary<string, object>> EntityFieldsForRead(IEnumerable<AxDataEntityViewField> fields)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var f in fields ?? Enumerable.Empty<AxDataEntityViewField>())
            {
                if (f == null) continue;
                var d = new Dictionary<string, object> { ["name"] = f.Name };
                var props = _output.NonDefaultScalars(f, "Name", "DataSource", "DataField", "Label", "HelpText", "Mandatory", "ExtendedDataType",
                    "EnumType", "IsComputedField", "ComputedFieldMethod");
                if (f is AxDataEntityViewMappedField m)
                {
                    d["dataSource"] = m.DataSource ?? "";
                    d["dataField"] = m.DataField ?? "";
                }
                else if (f is AxDataEntityViewUnmappedField u)
                {
                    d["fieldType"] = "Unmapped" + u.GetType().Name.Substring("AxDataEntityViewUnmappedField".Length);
                    if (!string.IsNullOrEmpty(u.ExtendedDataType)) d["extendedDataType"] = u.ExtendedDataType;
                    if (u is AxDataEntityViewUnmappedFieldEnum ue && !string.IsNullOrEmpty(ue.EnumType)) d["enumType"] = ue.EnumType;
                    // isComputedField defaults to Yes: a virtual field says false so the read output saves back as it is.
                    d["isComputedField"] = u.IsComputedField == NoYes.Yes;
                    if (!string.IsNullOrEmpty(u.ComputedFieldMethod)) d["computedFieldMethod"] = u.ComputedFieldMethod;
                    // computed: SQL column from a static method; virtual: set in X++ (postLoad), not filterable in SQL.
                    d["kind"] = u.IsComputedField == NoYes.Yes ? "computed" : "virtual";
                }
                if (!string.IsNullOrEmpty(f.Label)) d["label"] = f.Label;
                if (!string.IsNullOrEmpty(f.HelpText)) d["helpText"] = f.HelpText;
                if (f.Mandatory == AutoNoYes.Yes) d["mandatory"] = true;
                else if (f.Mandatory == AutoNoYes.No) d["mandatory"] = false;
                if (props.Count > 0) d["properties"] = props;
                list.Add(d);
            }
            return list;
        }

        public List<Dictionary<string, object>> EntityKeysForRead(IEnumerable<AxDataEntityViewKey> keys) =>
            (keys ?? Enumerable.Empty<AxDataEntityViewKey>()).Where(k => k != null).Select(k => new Dictionary<string, object>
            {
                ["name"] = k.Name,
                ["fields"] = k.Fields.Select(f => f.DataField ?? f.Name).ToList(),
            }).ToList();

        public List<Dictionary<string, object>> EntityRelationsForRead(IEnumerable<AxDataEntityViewRelation> relations)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var r in relations ?? Enumerable.Empty<AxDataEntityViewRelation>())
            {
                if (r == null) continue;
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["relatedDataEntity"] = r.RelatedDataEntity ?? "" };
                var props = _output.NonDefaultScalars(r, "Name", "RelatedDataEntity");
                if (props.Count > 0) d["properties"] = props;
                var constraints = new List<Dictionary<string, object>>();
                foreach (var c in r.Constraints ?? Enumerable.Empty<AxDataEntityViewRelationConstraint>())
                {
                    if (c is AxDataEntityViewRelationConstraintField cf)
                        constraints.Add(new Dictionary<string, object> { ["field"] = cf.Field, ["relatedField"] = cf.RelatedField });
                    else if (c is AxDataEntityViewRelationConstraintFixed fx)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "Fixed", ["field"] = fx.Field, ["value"] = fx.Value });
                    else if (c is AxDataEntityViewRelationConstraintRelatedFixed rf)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "RelatedFixed", ["relatedField"] = rf.RelatedField, ["value"] = rf.Value });
                }
                d["constraints"] = constraints;
                list.Add(d);
            }
            return list;
        }

        public List<Dictionary<string, object>> EntityRangesForRead(IEnumerable<AxDataEntityViewRange> ranges) =>
            (ranges ?? Enumerable.Empty<AxDataEntityViewRange>()).Where(r => r != null).Select(r =>
            {
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["field"] = r.Field };
                if (r.Value != null) d["value"] = r.Value;
                return d;
            }).ToList();

        public List<Dictionary<string, object>> ViewFieldsForRead(IEnumerable<AxViewField> fields)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var f in fields ?? Enumerable.Empty<AxViewField>())
            {
                if (f == null) continue;
                var d = new Dictionary<string, object> { ["name"] = f.Name };
                if (f is AxViewFieldBound b)
                {
                    d["dataSource"] = b.DataSource ?? "";
                    d["dataField"] = b.DataField ?? "";
                }
                else if (f is AxViewFieldComputed c)
                {
                    d["fieldType"] = "Computed" + c.GetType().Name.Substring("AxViewFieldComputed".Length);
                    d["viewMethod"] = !string.IsNullOrEmpty(c.ViewMethod) ? c.ViewMethod : c.Method;
                    d["kind"] = "computed";
                    if (!string.IsNullOrEmpty(c.ExtendedDataType)) d["extendedDataType"] = c.ExtendedDataType;
                    if (c is AxViewFieldComputedEnum ce && !string.IsNullOrEmpty(ce.EnumType)) d["enumType"] = ce.EnumType;
                }
                if (!string.IsNullOrEmpty(f.Label)) d["label"] = f.Label;
                if (!string.IsNullOrEmpty(f.HelpText)) d["helpText"] = f.HelpText;
                var props = _output.NonDefaultScalars(f, "Name", "DataSource", "DataField", "Label", "HelpText", "ViewMethod", "Method",
                    "ExtendedDataType", "EnumType");
                if (props.Count > 0) d["properties"] = props;
                list.Add(d);
            }
            return list;
        }

        public List<Dictionary<string, object>> ViewRelationsForRead(IEnumerable<AxViewRelation> relations)
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var r in relations ?? Enumerable.Empty<AxViewRelation>())
            {
                if (r == null) continue;
                var d = new Dictionary<string, object> { ["name"] = r.Name, ["relatedTable"] = r.RelatedTable ?? "" };
                var props = _output.NonDefaultScalars(r, "Name", "RelatedTable");
                if (props.Count > 0) d["properties"] = props;
                var constraints = new List<Dictionary<string, object>>();
                foreach (var c in r.Constraints ?? Enumerable.Empty<AxViewRelationConstraint>())
                {
                    if (c is AxViewRelationConstraintField cf)
                        constraints.Add(new Dictionary<string, object> { ["field"] = cf.Field, ["relatedField"] = cf.RelatedField });
                    else if (c is AxViewRelationConstraintFixed fx)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "Fixed", ["field"] = fx.Field, ["value"] = fx.Value });
                    else if (c is AxViewRelationConstraintRelatedFixed rf)
                        constraints.Add(new Dictionary<string, object> { ["constraintType"] = "RelatedFixed", ["relatedField"] = rf.RelatedField, ["value"] = rf.Value });
                }
                d["constraints"] = constraints;
                list.Add(d);
            }
            return list;
        }
    }
}
