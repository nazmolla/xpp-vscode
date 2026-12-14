using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using XppVsCode.Server.Host;

namespace XppVsCode.Server.Tools
{
    /// <summary>
    /// Code search pre-index: after the first metadata load, fills the source cache of Microsoft's models on a background
    /// thread so the first search does not read every element. One server process at a time does it (the extension and
    /// Copilot each run one), and cached units are skipped, so later starts only check the cache headers.
    /// </summary>
    internal interface ISourceIndexWarmer
    {
        /// <summary>Starts the pre-index once the first metadata load completes.</summary>
        void StartAfterFirstLoad(MetadataHost host);
    }

    internal sealed class SourceIndexWarmer : ISourceIndexWarmer
    {
        private readonly ISourceStore _sources;
        private readonly IEnumerable<string> _objectTypes;
        private int _started;

        public SourceIndexWarmer(ISourceStore sources, IEnumerable<string> objectTypes)
        {
            _sources = sources ?? throw new ArgumentNullException(nameof(sources));
            _objectTypes = objectTypes ?? throw new ArgumentNullException(nameof(objectTypes));
        }

        public void StartAfterFirstLoad(MetadataHost host)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            host.FirstLoaded += () => Start(host.Config.ConfigurationFilePath ?? "");
        }

        private void Start(string configuration)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            var thread = new Thread(() => Run(configuration)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Code search pre-index" };
            thread.Start();
        }

        private void Run(string configuration)
        {
            Mutex mutex = null;
            bool owned = false;
            try
            {
                mutex = new Mutex(false, @"Local\XppVsCode.SourcePrefill." + Hash(configuration));
                try { owned = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) { Log.Write("Code search pre-index: another F&O Studio server is doing it."); return; }
                var watch = Stopwatch.StartNew();
                int read = _sources.Prefill(_objectTypes, CancellationToken.None);
                Log.Write("Code search pre-index: " + (read == 0 ? "up to date" : read + " unit(s) read") + " in " + watch.Elapsed.TotalSeconds.ToString("0") + " s.");
            }
            catch (Exception ex)
            {
                Log.Write("Code search pre-index failed: " + ex.Message);
            }
            finally
            {
                if (owned) mutex.ReleaseMutex();
                mutex?.Dispose();
            }
        }

        private static string Hash(string text)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
        }
    }
}
