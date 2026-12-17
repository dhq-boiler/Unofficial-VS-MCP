using System;
using System.IO;
using System.Linq;
using System.Text;

namespace VsMcp.Extension.Tools
{
    internal sealed class DiskEditVersion
    {
        private readonly byte[] bytes;
        private readonly DateTime modified;

        private DiskEditVersion(byte[] bytes, DateTime modified = default)
        {
            this.bytes = bytes;
            this.modified = modified;
        }

        public bool Exists => bytes != null;

        public string ReadText()
        {
            if (!Exists) return "";
            using (var reader = new StreamReader(new MemoryStream(bytes)))
                return reader.ReadToEnd();
        }

        public static DiskEditVersion Capture(string path)
        {
            try
            {
                using (var file = File.OpenRead(path))
                    return Capture(file);
            }
            catch (FileNotFoundException) { return new DiskEditVersion(null); }
            catch (DirectoryNotFoundException) { return new DiskEditVersion(null); }
        }

        private static DiskEditVersion Capture(FileStream file)
        {
            using (var copy = new MemoryStream())
            {
                file.CopyTo(copy);
                return new DiskEditVersion(copy.ToArray(), File.GetLastWriteTimeUtc(file.Name));
            }
        }

        public void Verify(DiskEditVersion current)
        {
            if (modified != current.modified || Exists != current.Exists || (Exists && !bytes.SequenceEqual(current.bytes)))
                throw new IOException("Edit conflict: the file changed. Read it again and prepare a new edit.");
        }

        public void Write(string path, string content)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            var staged = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, Encoding.UTF8))
                    writer.Write(content);

                if (!Exists)
                {
                    try { File.Move(staged, path); }
                    catch (IOException) when (File.Exists(path))
                    {
                        throw new IOException("Edit conflict: the destination was created after the edit was prepared.");
                    }
                    return;
                }
                var backup = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".bak");
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    Verify(Capture(file));
                    try
                    {
                        File.Replace(staged, path, backup);
                    }
                    catch (Exception error) when (File.Exists(backup))
                    {
                        throw new IOException($"Replacement failed. Inspect '{path}' before retrying. Recover the previous file from '{backup}'.", error);
                    }
                    // Delete sharing allows a rename after verification. The backup contains the file actually replaced.
                    try
                    {
                        using (var replaced = File.OpenRead(backup))
                            Verify(Capture(replaced));
                    }
                    catch (Exception error)
                    {
                        throw new IOException($"Edit conflict: replacement occurred but the previous file could not be verified. Inspect '{path}' and recover the previous file from '{backup}' before retrying.", error);
                    }
                    try
                    {
                        File.Delete(backup);
                    }
                    catch (Exception error)
                    {
                        throw new IOException($"The edit was applied, but the verified backup could not be removed. Inspect '{backup}' before removing it. Do not retry the edit.", error);
                    }
                }
            }
            finally
            {
                File.Delete(staged);
            }
        }

        public static string ReplaceUnique(string original, string oldText, string newText)
        {
            if (string.IsNullOrEmpty(oldText))
                throw new ArgumentException("Parameter 'oldText' is required for partial replacement");
            int index = original.IndexOf(oldText, StringComparison.Ordinal);
            if (index < 0) throw new InvalidOperationException("oldText not found in file");
            if (original.IndexOf(oldText, index + 1, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("oldText appears multiple times in the file. Provide more context to make it unique.");
            return original.Substring(0, index) + newText + original.Substring(index + oldText.Length);
        }
    }
}
