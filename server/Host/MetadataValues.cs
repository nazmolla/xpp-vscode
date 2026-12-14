using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;

namespace XppVsCode.Server.Host
{
    /// <summary>Property values of elements read through the metadata API, by property name (the element types differ per kind).</summary>
    internal static class MetadataValues
    {
        /// <summary>
        /// The property's value as text, or null when the property is not set: its default value, which the metadata
        /// serializer leaves out of the element (so, e.g., a menu item's ObjectType reads as unset rather than its default).
        /// </summary>
        public static string Value(object owner, string property)
        {
            if (owner == null) return null;
            var info = owner.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
            if (info == null || info.GetIndexParameters().Length > 0) return null;
            object value = info.GetValue(owner);
            if (value == null) return null;
            var defaultValue = info.GetCustomAttribute<DefaultValueAttribute>();
            if (defaultValue != null && (Equals(value, defaultValue.Value) || string.Equals(value.ToString(), defaultValue.Value?.ToString(), StringComparison.Ordinal)))
                return null;
            var specified = owner.GetType().GetProperty(property + "Specified", BindingFlags.Public | BindingFlags.Instance);
            if (specified?.PropertyType == typeof(bool) && !(bool)specified.GetValue(owner)) return null;
            var shouldSerialize = owner.GetType().GetMethod("ShouldSerialize" + property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (shouldSerialize?.ReturnType == typeof(bool) && !(bool)shouldSerialize.Invoke(owner, null)) return null;
            return value.ToString();
        }

        /// <summary>The items of a collection property (none when it is missing or empty).</summary>
        public static IEnumerable<object> Items(object owner, string collection)
        {
            var value = owner?.GetType().GetProperty(collection, BindingFlags.Public | BindingFlags.Instance)?.GetValue(owner);
            return value is IEnumerable items && !(value is string) ? items.Cast<object>().Where(i => i != null) : Enumerable.Empty<object>();
        }

        /// <summary>The value of a property that holds an object (e.g. a grant), or null.</summary>
        public static object Child(object owner, string property) =>
            owner?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(owner);
    }
}
