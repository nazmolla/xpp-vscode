using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Dynamics.AX.Metadata.MetaModel;

namespace XppVsCode.Server.ElementTypes.Handlers.Reports
{
    /// <summary>
    /// Stateless validation helpers for SSRS report layout/style templates (RDL measurements, colors,
    /// font weights/styles, border styles) and embedded image MIME / base64 payloads.
    /// </summary>
    internal static class ReportStyleValidationHelpers
    {
        internal static readonly string[] AllowedImageMimeTypes =
        {
            "image/png",
            "image/jpeg",
            "image/gif",
            "image/bmp"
        };

        private static readonly HashSet<string> AllowedMimeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "image/png", "image/x-png",
            "image/jpeg", "image/jpg", "image/pjpeg",
            "image/gif",
            "image/bmp", "image/x-ms-bmp"
        };

        private static readonly Regex RdlSizeRegex =
            new Regex(@"^(?<num>\d+(?:\.\d+)?)\s*(?<unit>pt|in|cm|mm|pc)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex HexColorRegex =
            new Regex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.Compiled);

        private static readonly HashSet<string> ValidFontWeights = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Default", "Normal", "Bold", "Thin", "ExtraLight", "Light", "Medium",
            "SemiBold", "ExtraBold", "Heavy", "Bolder", "Lighter",
            "100", "200", "300", "400", "500", "600", "700", "800", "900"
        };

        private static readonly HashSet<string> ValidFontStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Default", "Normal", "Italic"
        };

        private static readonly HashSet<string> ValidBorderStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Default", "None", "Dotted", "Dashed", "Solid", "Double", "Groove", "Ridge", "Inset", "Outset"
        };

        internal static void ValidateEmbeddedImage(
            string mimeType,
            string base64Data,
            string basePath,
            List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(mimeType))
            {
                issues.Add(new ValidationIssue(
                    basePath + ".MimeType",
                    "MimeType is required on embedded report images.",
                    allowedValues: AllowedImageMimeTypes));
            }
            else if (!AllowedMimeSet.Contains(mimeType.Trim()))
            {
                issues.Add(new ValidationIssue(
                    basePath + ".MimeType",
                    "Unsupported image MimeType '" + mimeType + "'.",
                    allowedValues: AllowedImageMimeTypes));
            }

            if (string.IsNullOrWhiteSpace(base64Data))
            {
                issues.Add(new ValidationIssue(
                    basePath + ".Base64Data",
                    "Base64Data (image payload) is required and cannot be empty."));
                return;
            }

            try
            {
                byte[] decoded = Convert.FromBase64String(base64Data.Trim());
                if (decoded.Length == 0)
                {
                    issues.Add(new ValidationIssue(basePath + ".Base64Data", "Decoded Base64Data cannot be 0 bytes."));
                }
            }
            catch (FormatException)
            {
                issues.Add(new ValidationIssue(basePath + ".Base64Data", "Base64Data is not valid base64-encoded binary data."));
            }
        }

        internal static void ValidateStyleObjectGraph(
            object root,
            string basePath,
            List<ValidationIssue> issues)
        {
            if (root == null) return;
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
            WalkStyleGraph(root, basePath, visited, issues);
        }

        private static void WalkStyleGraph(
            object node,
            string path,
            HashSet<object> visited,
            List<ValidationIssue> issues)
        {
            if (node == null || !visited.Add(node))
                return;

            if (node is AxReportFont font)
            {
                ValidateRdlSize(font.FontSize, path + ".FontSize", allowZero: false, issues);
                ValidateColor(font.Color, path + ".Color", issues);
                if (!string.IsNullOrWhiteSpace(font.FontWeight)
                    && !font.FontWeight.TrimStart().StartsWith("=", StringComparison.Ordinal)
                    && !ValidFontWeights.Contains(font.FontWeight.Trim()))
                {
                    issues.Add(new ValidationIssue(path + ".FontWeight", "Invalid FontWeight '" + font.FontWeight + "'."));
                }
                if (!string.IsNullOrWhiteSpace(font.FontStyle)
                    && !font.FontStyle.TrimStart().StartsWith("=", StringComparison.Ordinal)
                    && !ValidFontStyles.Contains(font.FontStyle.Trim()))
                {
                    issues.Add(new ValidationIssue(path + ".FontStyle", "Invalid FontStyle '" + font.FontStyle + "'."));
                }
                return;
            }

            if (node is AxReportBorderWidth bw)
            {
                ValidateRdlSize(bw.Default, path + ".Default", allowZero: true, issues);
                ValidateRdlSize(bw.Left, path + ".Left", allowZero: true, issues);
                ValidateRdlSize(bw.Right, path + ".Right", allowZero: true, issues);
                ValidateRdlSize(bw.Top, path + ".Top", allowZero: true, issues);
                ValidateRdlSize(bw.Bottom, path + ".Bottom", allowZero: true, issues);
                return;
            }

            if (node is AxReportBorderColor bc)
            {
                ValidateColor(bc.Default, path + ".Default", issues);
                ValidateColor(bc.Left, path + ".Left", issues);
                ValidateColor(bc.Right, path + ".Right", issues);
                ValidateColor(bc.Top, path + ".Top", issues);
                ValidateColor(bc.Bottom, path + ".Bottom", issues);
                return;
            }

            if (node is AxReportBorderStyle bs)
            {
                ValidateBorderStyleSide(bs.Default, path + ".Default", issues);
                ValidateBorderStyleSide(bs.Left, path + ".Left", issues);
                ValidateBorderStyleSide(bs.Right, path + ".Right", issues);
                ValidateBorderStyleSide(bs.Top, path + ".Top", issues);
                ValidateBorderStyleSide(bs.Bottom, path + ".Bottom", issues);
                return;
            }

            if (node is AxReportPadding pad)
            {
                ValidateRdlSize(pad.Left, path + ".Left", allowZero: true, issues);
                ValidateRdlSize(pad.Right, path + ".Right", allowZero: true, issues);
                ValidateRdlSize(pad.Top, path + ".Top", allowZero: true, issues);
                ValidateRdlSize(pad.Bottom, path + ".Bottom", allowZero: true, issues);
                return;
            }

            if (node is AxReportSize sz)
            {
                ValidateRdlSize(sz.Width, path + ".Width", allowZero: false, issues);
                ValidateRdlSize(sz.Height, path + ".Height", allowZero: false, issues);
                return;
            }

            if (node is AxReportCellStyle cellStyle)
            {
                ValidateColor(cellStyle.BackgroundColor, path + ".BackgroundColor", issues);
            }
            else if (node is AxReportSectionStyle secStyle)
            {
                ValidateColor(secStyle.BackgroundColor, path + ".BackgroundColor", issues);
            }

            foreach (PropertyInfo prop in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    continue;
                if (prop.Name.EndsWith("Adapter", StringComparison.Ordinal) || prop.Name == "Conflicts" || prop.Name == "Owner")
                    continue;

                Type pt = prop.PropertyType;
                if (pt == typeof(string) || pt.IsValueType || pt.IsEnum)
                    continue;

                object child;
                try { child = prop.GetValue(node); }
                catch { continue; }
                if (child == null) continue;

                if (child is IEnumerable list && !(child is string))
                {
                    int idx = 0;
                    foreach (object item in list)
                    {
                        if (item != null && !item.GetType().IsValueType && !(item is string))
                            WalkStyleGraph(item, path + "." + prop.Name + "[" + idx + "]", visited, issues);
                        idx++;
                    }
                }
                else
                {
                    WalkStyleGraph(child, path + "." + prop.Name, visited, issues);
                }
            }
        }

        internal static void ValidateRdlSize(string value, string path, bool allowZero, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string trimmed = value.Trim();
            if (trimmed.StartsWith("=", StringComparison.Ordinal) || string.Equals(trimmed, "Default", StringComparison.OrdinalIgnoreCase))
                return;

            var match = RdlSizeRegex.Match(trimmed);
            if (!match.Success)
            {
                issues.Add(new ValidationIssue(
                    path,
                    "Invalid RDL size '" + value + "'; expected positive number with unit pt, in, cm, mm, or pc (e.g. '8pt', '0.5in')."));
                return;
            }

            double num = double.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
            if (!allowZero && num <= 0)
            {
                issues.Add(new ValidationIssue(path, "RDL size '" + value + "' must be greater than zero."));
            }
        }

        internal static void ValidateColor(string value, string path, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string trimmed = value.Trim();
            if (trimmed.StartsWith("=", StringComparison.Ordinal)
                || string.Equals(trimmed, "Default", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "Transparent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "NoColor", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (HexColorRegex.IsMatch(trimmed))
                return;

            Color named = Color.FromName(trimmed);
            if (!named.IsKnownColor)
            {
                issues.Add(new ValidationIssue(
                    path,
                    "Invalid RDL color '" + value + "'; use a known color name (e.g. 'Black', 'White'), hex '#RRGGBB', or RDL expression '=...'." ));
            }
        }

        private static void ValidateBorderStyleSide(string value, string path, List<ValidationIssue> issues)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string trimmed = value.Trim();
            if (trimmed.StartsWith("=", StringComparison.Ordinal))
                return;
            if (!ValidBorderStyles.Contains(trimmed))
            {
                issues.Add(new ValidationIssue(path, "Invalid BorderStyle '" + value + "'."));
            }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
