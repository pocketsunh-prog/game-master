using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Serialization;

namespace GameMaster
{
    /// <summary>
    /// One saved address, in a form friendly to XmlSerializer. Mirrors
    /// <see cref="FrozenEntry"/> but with the raw value bytes encoded as hex,
    /// which serializes cleanly where a byte[] would not.
    /// </summary>
    public class SavedEntry
    {
        public long   Address;
        public int    Type;     // (int)ScanType
        public string Text;
        public string DataHex;
        public bool   Frozen;
    }

    /// <summary>
    /// Root document of a per-process save file. One file per process keeps a
    /// save/read from having to preserve other processes' entries, and lets a
    /// user share or delete the bookmarks for a single game.
    /// </summary>
    public class SaveFile
    {
        public int Version = 1;
        public List<SavedEntry> Entries = new List<SavedEntry>();
    }

    /// <summary>
    /// Loads and saves the saved-address table to per-process XML files in a
    /// "saves" folder next to the executable, so a session's addresses survive
    /// closing the app. Auto-load restores the entries for the attached process;
    /// auto-save writes the file on every change. All failures are non-fatal:
    /// the in-memory table keeps working, the tool just won't persist.
    /// </summary>
    internal static class SaveData
    {
        private const int CurrentVersion = 1;

        /// <summary>Set by tests to redirect saves out of the real folder.</summary>
        internal static string OverrideDirectory = null;

        public static string SaveDirectory
        {
            get
            {
                if (OverrideDirectory != null) return OverrideDirectory;

                string dir = Path.Combine(
                    Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "saves");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static string FilePath(string processName)
        {
            return Path.Combine(SaveDirectory, SafeName(processName) + ".xml");
        }

        /// <summary>
        /// Default file name suggested in the save dialog for a process, e.g.
        /// "MyGame.xml". Mirrors the auto-save naming so the suggested file
        /// matches what the silent save would have written.
        /// </summary>
        public static string DefaultFileName(string processName)
        {
            return SafeName(processName) + ".xml";
        }

        /// <summary>
        /// Process names rarely contain anything exotic, but ProcessName can in
        /// principle include characters that are illegal in a filename, so strip
        /// anything that is not a letter, digit, dash, dot or underscore.
        /// </summary>
        private static string SafeName(string name)
        {
            if (name == null) return "unknown";
            string cleaned = "";
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsLetterOrDigit(c) || c == '-' || c == '.' || c == '_')
                    cleaned += c;
                else
                    cleaned += '_';
            }
            if (cleaned.Length == 0) cleaned = "unknown";
            return cleaned;
        }

        // -----------------------------------------------------------------
        // Byte[] <-> hex helpers
        // -----------------------------------------------------------------

        public static string BytesToHex(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            string s = BitConverter.ToString(data);
            return s.Replace("-", "");
        }

        public static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return new byte[0];
            if (hex.Length % 2 != 0) hex = "0" + hex;   // be lenient on odd lengths
            byte[] bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }

        // -----------------------------------------------------------------
        // File I/O
        // -----------------------------------------------------------------

        public static void Save(string processName, List<SavedEntry> entries)
        {
            SaveToFile(FilePath(processName), entries);
        }

        public static List<SavedEntry> Load(string processName)
        {
            return LoadFromFile(FilePath(processName));
        }

        // -----------------------------------------------------------------
        // Explicit-path I/O (used by the Save/Load file dialogs)
        // -----------------------------------------------------------------

        /// <summary>
        /// Writes the given entries to an exact file path chosen by the user.
        /// The folder is created if it does not exist. Non-fatal: the in-memory
        /// table keeps working, the export just does not persist.
        /// </summary>
        public static void SaveToFile(string path, List<SavedEntry> entries)
        {
            if (string.IsNullOrEmpty(path)) return;

            SaveFile file = new SaveFile();
            file.Version = CurrentVersion;
            if (entries != null) file.Entries = entries;

            try
            {
                string folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                    Directory.CreateDirectory(folder);

                XmlSerializer ser = new XmlSerializer(typeof(SaveFile));
                using (StreamWriter w = new StreamWriter(path))
                    ser.Serialize(w, file);
            }
            catch
            {
                // Non-fatal: a read-only target, for example. The in-memory table
                // keeps working; we just don't persist.
            }
        }

        /// <summary>
        /// Reads entries from an exact file path chosen by the user. Returns an
        /// empty list when the file is missing or unreadable, matching <see
        /// cref="Load(string)"/>.
        /// </summary>
        public static List<SavedEntry> LoadFromFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new List<SavedEntry>();

            try
            {
                XmlSerializer ser = new XmlSerializer(typeof(SaveFile));
                using (StreamReader r = new StreamReader(path))
                {
                    SaveFile file = (SaveFile)ser.Deserialize(r);
                    return file.Entries != null ? file.Entries : new List<SavedEntry>();
                }
            }
            catch
            {
                // Corrupt or unreadable file -- start clean rather than fail.
                return new List<SavedEntry>();
            }
        }
    }
}
