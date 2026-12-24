using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace XppVsCode.Server.Host.TaskRecording
{
    /// <summary>Reads the recording XML of a Task Recorder file.</summary>
    public interface ITaskRecordingSource
    {
        /// <summary>The Recording.xml bytes of a developer recording (.xml) or an RSAT/LCS recording package (.axtr).
        /// Throws <see cref="InvalidDataException"/> with a message for the user when the file can't be used.</summary>
        byte[] ReadRecordingXml(string path);
    }

    /// <summary>A developer recording (.xml, Task Recorder's "Save as developer recording") or an .axtr package (a ZIP whose
    /// Recording.xml is the same document). Only that one entry is read, into memory and size-bounded: nothing is extracted.</summary>
    public sealed class TaskRecordingFileReader : ITaskRecordingSource
    {
        public const string PackageEntry = "Recording.xml";
        private readonly long _maxBytes;

        public TaskRecordingFileReader(long maxBytes = 50L * 1024 * 1024)
        {
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            _maxBytes = maxBytes;
        }

        public byte[] ReadRecordingXml(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("recordingPath is required: the absolute path of a developer recording (.xml) or a recording package (.axtr).");
            if (!Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidDataException("recordingPath must be an absolute local path: " + path);
            string full = Path.GetFullPath(path);
            string extension = Path.GetExtension(full).ToLowerInvariant();
            if (extension != ".xml" && extension != ".axtr")
                throw new InvalidDataException("Not a task recording: " + Path.GetFileName(full) + ". Use a developer recording (.xml) or a recording package (.axtr).");
            if (!File.Exists(full))
                throw new InvalidDataException("File not found: " + full);

            if (extension == ".xml")
            {
                long length = new FileInfo(full).Length;
                if (length > _maxBytes)
                    throw new InvalidDataException(Path.GetFileName(full) + " is larger than " + (_maxBytes / (1024 * 1024)) + " MB.");
                return File.ReadAllBytes(full);
            }

            try
            {
                using (var zip = ZipFile.OpenRead(full))
                {
                    // The entry at the package root only: no folders, so no path in the package can point elsewhere.
                    var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, PackageEntry, StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                        throw new InvalidDataException(Path.GetFileName(full) + " has no " + PackageEntry + ": not a task recording package.");
                    if (entry.Length > _maxBytes)
                        throw new InvalidDataException(PackageEntry + " in " + Path.GetFileName(full) + " is larger than " + (_maxBytes / (1024 * 1024)) + " MB.");
                    using (var stream = entry.Open())
                        return ReadBounded(stream, Path.GetFileName(full));
                }
            }
            catch (InvalidDataException) { throw; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                throw new InvalidDataException("Can't read " + Path.GetFileName(full) + ": " + ex.Message);
            }
        }

        // The declared size of an entry can lie: count what is actually decompressed.
        private byte[] ReadBounded(Stream stream, string fileName)
        {
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > _maxBytes)
                        throw new InvalidDataException(PackageEntry + " in " + fileName + " is larger than " + (_maxBytes / (1024 * 1024)) + " MB.");
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
        }
    }
}
