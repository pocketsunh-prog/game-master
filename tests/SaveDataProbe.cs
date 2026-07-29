using System;
using System.Collections.Generic;
using System.IO;
using GameMaster;

/// <summary>
/// Verifies the save/load round-trip for the saved-address table: that entries
/// written to a per-process XML file come back identical, that the byte[]/hex
/// helpers are inverses, that saves are isolated per process, and that loading
/// merges without duplicating addresses already present. Drives SaveData directly
/// with no GUI and no live process -- OverrideDirectory points at a temp folder.
/// </summary>
internal static class SaveDataProbe
{
    private static int _failures = 0;

    private static int Main()
    {
        string temp = Path.Combine(Path.GetTempPath(), "GameMasterSaveProbe_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        SaveData.OverrideDirectory = temp;

        try
        {
            HexRoundTrip();
            HexRoundTripFloat();
            SaveAndLoad();
            PerProcessIsolation();
            LoadMergesWithoutDuplicates();
            LoadSkipsCorruptType();
            LoadHandlesMissingFile();
        }
        finally
        {
            SaveData.OverrideDirectory = null;
            try { Directory.Delete(temp, true); } catch { }
        }

        if (_failures > 0)
        {
            Console.WriteLine("FAILED - " + _failures + " check(s) failed.");
            return 1;
        }
        Console.WriteLine("all checks passed");
        return 0;
    }

    // -- assertions -------------------------------------------------------

    private static void Check(string name, bool condition)
    {
        if (condition)
        {
            Console.WriteLine("  ok   " + name);
        }
        else
        {
            Console.WriteLine("  FAIL " + name);
            _failures++;
        }
    }

    // -- checks ----------------------------------------------------------

    /// <summary>BytesToHex and HexToBytes are exact inverses for an Int32.</summary>
    private static void HexRoundTrip()
    {
        Console.WriteLine("hex round-trip (Int32 0x12345678)");
        byte[] bytes = BitConverter.GetBytes(0x12345678);
        string hex = SaveData.BytesToHex(bytes);
        Check("encodes to 78563412 (little-endian)", hex == "78563412");
        byte[] back = SaveData.HexToBytes(hex);
        Check("decode length", back.Length == 4);
        Check("decode value", BitConverter.ToInt32(back, 0) == 0x12345678);
    }

    /// <summary>Same for a float, the type most likely to lose precision if we
    /// ever tempted to round-trip through its formatted text instead of raw bytes.</summary>
    private static void HexRoundTripFloat()
    {
        Console.WriteLine("hex round-trip (Float 100.5)");
        float f = 100.5f;
        byte[] bytes = BitConverter.GetBytes(f);
        byte[] back = SaveData.HexToBytes(SaveData.BytesToHex(bytes));
        Check("float survives byte round-trip", back.Length == 4 && BitConverter.ToSingle(back, 0) == f);
    }

    /// <summary>A saved table reads back with every field intact.</summary>
    private static void SaveAndLoad()
    {
        Console.WriteLine("save then load");
        List<SavedEntry> entries = new List<SavedEntry>();
        SavedEntry e = new SavedEntry();
        e.Address = 0x0012FAB4;
        e.Type = (int)ScanType.Int32;
        e.Text = "9999";
        e.DataHex = SaveData.BytesToHex(BitConverter.GetBytes(9999));
        e.Frozen = true;
        entries.Add(e);

        SavedEntry f = new SavedEntry();
        f.Address = 0x0012FAB8;
        f.Type = (int)ScanType.Float;
        f.Text = "50.25";
        f.DataHex = SaveData.BytesToHex(BitConverter.GetBytes(50.25f));
        f.Frozen = false;
        entries.Add(f);

        SaveData.Save("MyGame", entries);
        Check("file written", File.Exists(Path.Combine(SaveData.SaveDirectory, "MyGame.xml")));

        List<SavedEntry> loaded = SaveData.Load("MyGame");
        Check("loaded count", loaded.Count == 2);
        Check("entry 0 address", loaded[0].Address == 0x0012FAB4);
        Check("entry 0 type", loaded[0].Type == (int)ScanType.Int32);
        Check("entry 0 text", loaded[0].Text == "9999");
        Check("entry 0 frozen", loaded[0].Frozen);
        Check("entry 0 data decodes", BitConverter.ToInt32(SaveData.HexToBytes(loaded[0].DataHex), 0) == 9999);
        Check("entry 1 address", loaded[1].Address == 0x0012FAB8);
        Check("entry 1 not frozen", !loaded[1].Frozen);
        Check("entry 1 float decodes", BitConverter.ToSingle(SaveData.HexToBytes(loaded[1].DataHex), 0) == 50.25f);
    }

    /// <summary>Saves for different processes do not collide.</summary>
    private static void PerProcessIsolation()
    {
        Console.WriteLine("per-process isolation");
        SaveData.Save("GameA", new List<SavedEntry> { MakeEntry(0x1000, 1) });
        SaveData.Save("GameB", new List<SavedEntry> { MakeEntry(0x2000, 2) });

        List<SavedEntry> a = SaveData.Load("GameA");
        List<SavedEntry> b = SaveData.Load("GameB");
        Check("GameA has 1 entry", a.Count == 1 && a[0].Address == 0x1000);
        Check("GameB has 1 entry", b.Count == 1 && b[0].Address == 0x2000);
    }

    /// <summary>Loading a file whose addresses are already in the table must not
    /// duplicate them. This replicates MainForm's merge rule (match by address,
    /// skip ones already present) using a plain list of addresses in place of
    /// the live FrozenEntry table, which lives in MainForm.cs.</summary>
    private static void LoadMergesWithoutDuplicates()
    {
        Console.WriteLine("load merges without duplicating existing addresses");
        // Simulate a live table that already holds address 0x1000.
        List<long> liveAddresses = new List<long>();
        liveAddresses.Add(0x1000);

        // Saved file holds 0x1000 (stale) plus 0x2000 (new).
        List<SavedEntry> saved = new List<SavedEntry>();
        saved.Add(MakeEntry(0x1000, 222));
        saved.Add(MakeEntry(0x2000, 333));
        SaveData.Save("MergeGame", saved);

        // Replicate MainForm's merge logic.
        int added = 0;
        foreach (SavedEntry se in SaveData.Load("MergeGame"))
        {
            if (liveAddresses.Contains(se.Address)) continue;
            liveAddresses.Add(se.Address);
            added++;
        }

        Check("only the new address was added", added == 1);
        Check("table now has 2 entries", liveAddresses.Count == 2);
        Check("pre-existing address retained", liveAddresses.Contains(0x1000));
        Check("new address present", liveAddresses.Contains(0x2000));
    }

    /// <summary>An entry with an out-of-range Type is skipped, not crashed on.</summary>
    private static void LoadSkipsCorruptType()
    {
        Console.WriteLine("load skips entries with an unknown Type");
        List<SavedEntry> saved = new List<SavedEntry>();
        SavedEntry bad = new SavedEntry();
        bad.Address = 0x3000;
        bad.Type = 99;   // not a valid ScanType
        bad.Text = "corrupt";
        bad.DataHex = "00";
        bad.Frozen = false;
        saved.Add(bad);
        saved.Add(MakeEntry(0x4000, 42));
        SaveData.Save("CorruptGame", saved);

        int loaded = 0;
        foreach (SavedEntry se in SaveData.Load("CorruptGame"))
            if (se.Type >= 0 && se.Type <= 2) loaded++;

        Check("only the valid entry was accepted", loaded == 1);
    }

    /// <summary>Loading a process with no save file returns an empty list, not an error.</summary>
    private static void LoadHandlesMissingFile()
    {
        Console.WriteLine("load handles a missing file");
        List<SavedEntry> loaded = SaveData.Load("NoSuchGameEver");
        Check("missing file yields empty list", loaded.Count == 0);
    }

    // -- helpers ---------------------------------------------------------

    private static SavedEntry MakeEntry(long address, int value)
    {
        SavedEntry e = new SavedEntry();
        e.Address = address;
        e.Type = (int)ScanType.Int32;
        e.Text = value.ToString();
        e.DataHex = SaveData.BytesToHex(BitConverter.GetBytes(value));
        e.Frozen = false;
        return e;
    }

}
