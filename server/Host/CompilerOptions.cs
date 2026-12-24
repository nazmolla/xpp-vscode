using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace XppVsCode.Server.Host
{
    /// <summary>The command-line options an installed compiler (xppc, LabelC, ...) takes, from its own help.</summary>
    public interface ICompilerOptions
    {
        /// <summary>The option of <paramref name="toolPath"/> whose name contains <paramref name="keyword"/> (e.g. "-notodos"
        /// for "todo") and that the tool accepts, or null when that compiler version has none.</summary>
        string Find(string toolPath, string keyword);
    }

    /// <summary>
    /// Reads a tool's options from "tool -?" and checks the one it returns on a run that stops at once (an unknown module):
    /// the help can name an option differently from what the parser takes (10.0.49 lists -notodo and accepts -notodos).
    /// Cached per tool file (path and timestamp), so the options follow the installed version.
    /// </summary>
    public sealed class CompilerOptions : ICompilerOptions
    {
        private static readonly Regex OptionLine = new Regex(@"^\s*-(?<name>[A-Za-z]\w*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private readonly ConcurrentDictionary<string, string[]> _options = new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _found = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Find(string toolPath, string keyword)
        {
            if (string.IsNullOrWhiteSpace(toolPath) || string.IsNullOrWhiteSpace(keyword) || !File.Exists(toolPath)) return null;
            string file = toolPath + "|" + File.GetLastWriteTimeUtc(toolPath).Ticks;
            return _found.GetOrAdd(file + "|" + keyword, _ =>
            {
                var names = _options.GetOrAdd(file, __ => Run(toolPath, "-?", out string help)
                    ? OptionLine.Matches(help).Cast<Match>().Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    : new string[0]);
                foreach (string name in names.Where(n => n.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0))
                    foreach (string candidate in new[] { name, name + "s" })
                        if (Run(toolPath, "-" + candidate + " -modelmodule=XppVsCodeOptionProbe", out string output)
                            && output.IndexOf("Invalid argument", StringComparison.OrdinalIgnoreCase) < 0)
                            return "-" + candidate;
                return null;
            });
        }

        private static bool Run(string toolPath, string arguments, out string output)
        {
            output = "";
            try
            {
                var info = new ProcessStartInfo(toolPath, arguments)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using (var process = Process.Start(info))
                {
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(60000)) { try { process.Kill(); } catch { } return false; }
                    output = stdout.Result + "\n" + stderr.Result;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Tools.McpLogger.Log("Could not run " + toolPath + " " + arguments + ": " + ex.Message);
                return false;
            }
        }
    }
}
