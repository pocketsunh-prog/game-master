using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace GameMaster
{
    /// <summary>
    /// One row in the process dropdown. Holding the pid as a field beats parsing it back
    /// out of the display text, which breaks as soon as the label gets richer.
    /// </summary>
    internal sealed class ProcessEntry
    {
        public int    Pid;
        public string Name;
        public string WindowTitle;
        public long   WorkingSet;
        public bool   IsService;
        public bool   HasWindow;

        public override string ToString()
        {
            string label = Name + "  (pid " + Pid + ")";
            if (!string.IsNullOrEmpty(WindowTitle)) label += "  -  " + WindowTitle;
            if (WorkingSet > 0) label += string.Format("  [{0:N0} MB]", WorkingSet / 1048576);
            if (IsService) label += "  {service}";
            return label;
        }
    }

    /// <summary>
    /// An address saved out of the scan results. It is re-written every freeze tick
    /// only while <see cref="Frozen"/> is set; unfrozen entries are just bookmarks.
    /// </summary>
    internal sealed class FrozenEntry
    {
        public long     Address;
        public ScanType Type;
        public byte[]   Data;
        public string   Text;
        public bool     Frozen;
    }

    internal sealed class MainForm : Form
    {
        // Displaying more than this many rows buys nothing and costs responsiveness;
        // the Found label always reports the true total.
        private const int MaxDisplayed = 100000;

        private readonly ProcessMemory _mem = new ProcessMemory();
        private ScanEngine  _engine;
        private ScanResults _results;
        private Thread      _worker;

        private ScanType _resultType = ScanType.Int32;
        private bool     _hasFirstScan;
        private bool     _scanning;

        private readonly List<FrozenEntry> _frozen = new List<FrozenEntry>();

        // -- process bar --
        private ComboBox _cboProcess;
        private Button   _btnRefresh, _btnAttach;
        private CheckBox _chkShowServices;
        private Label    _lblStatus;

        // -- scan bar --
        private TextBox  _txtValue;
        private ComboBox _cboType, _cboFilter;
        private Button   _btnFirst, _btnNext, _btnNew, _btnStop;
        private CheckBox _chkAligned, _chkMapped;
        private ProgressBar _progress;
        private Label    _lblFound;

        // -- results --
        private TabControl _tabs;
        private ListView   _lvResults;

        // -- nearby (memory neighbourhood) tab --
        private TabPage  _tabNearby;
        private ListView _lvNearby;
        private TextBox  _txtNearbyAddress;
        private ComboBox _cboNearbyType, _cboNearbySpan;
        private Button   _btnNearbyGo;
        private Label    _lblNearbyStatus;

        /// <summary>Base address of the neighbourhood, or -1 when nothing is loaded.</summary>
        private long _nearbyBase = -1;
        private long _nearbyStart;          // address of the first listed row
        private int  _nearbyCount;          // rows currently listed
        private ScanType _nearbyType = ScanType.Int32;

        // -- nearby hex viewer tab --
        private TabPage  _tabHex;
        private ListView _lvHex;
        private TextBox  _txtHexAddress;
        private ComboBox _cboHexRange;
        private ComboBox _cboHexRowSize;
        private Button   _btnHexGo;
        private Label    _lblHexStatus;

        /// <summary>Base address of the hex dump, or -1 when nothing is loaded.</summary>
        private long _hexBase = -1;
        private long _hexStart;             // address of the first row
        private int  _hexRows;              // row count currently listed
        private byte[] _hexBuf;             // cached raw bytes for the whole window

        // -- saved / frozen table --
        private ListView _lvFrozen;
        private Button   _btnSaveFrozen, _btnLoadFrozen, _btnRemoveFrozen, _btnClearFrozen;

        // Fully qualified: System.Threading is also in scope and defines a Timer.
        private System.Windows.Forms.Timer _refreshTimer;   // repaints visible values
        private System.Windows.Forms.Timer _freezeTimer;    // re-pokes frozen addresses

        public MainForm()
        {
            BuildUi();
            RefreshProcessList();
            UpdateControlState();
        }

        // =================================================================
        // UI construction
        // =================================================================

        private void BuildUi()
        {
            Text = "Game Master - memory scanner";
            ClientSize = new Size(880, 660);
            MinimumSize = new Size(720, 560);
            Font = new Font("Segoe UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;

            // ---------------- process bar ----------------
            GroupBox grpProc = new GroupBox();
            grpProc.Text = "Target process";
            grpProc.Location = new Point(10, 8);
            grpProc.Size = new Size(860, 104);
            grpProc.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(grpProc);

            _cboProcess = new ComboBox();
            _cboProcess.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboProcess.Location = new Point(12, 24);
            _cboProcess.Size = new Size(560, 24);
            _cboProcess.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            grpProc.Controls.Add(_cboProcess);

            _btnRefresh = new Button();
            _btnRefresh.Text = "Refresh";
            _btnRefresh.Location = new Point(580, 23);
            _btnRefresh.Size = new Size(80, 26);
            _btnRefresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRefresh.Click += delegate { RefreshProcessList(); };
            grpProc.Controls.Add(_btnRefresh);

            _btnAttach = new Button();
            _btnAttach.Text = "Attach";
            _btnAttach.Location = new Point(666, 23);
            _btnAttach.Size = new Size(90, 26);
            _btnAttach.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnAttach.Click += OnAttach;
            grpProc.Controls.Add(_btnAttach);

            _chkShowServices = new CheckBox();
            _chkShowServices.Text = "Show service and system processes";
            _chkShowServices.Location = new Point(14, 54);
            _chkShowServices.Size = new Size(250, 22);
            _chkShowServices.Checked = false;
            _chkShowServices.CheckedChanged += delegate { RefreshProcessList(); };
            grpProc.Controls.Add(_chkShowServices);

            _lblStatus = new Label();
            _lblStatus.Text = "Not attached.";
            _lblStatus.Location = new Point(14, 80);
            _lblStatus.Size = new Size(740, 18);
            _lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _lblStatus.ForeColor = Color.DimGray;
            grpProc.Controls.Add(_lblStatus);

            // ---------------- scan bar ----------------
            GroupBox grpScan = new GroupBox();
            grpScan.Text = "Scan";
            grpScan.Location = new Point(10, 118);
            grpScan.Size = new Size(860, 116);
            grpScan.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(grpScan);

            Label lblVal = new Label();
            lblVal.Text = "Value:";
            lblVal.Location = new Point(12, 28);
            lblVal.Size = new Size(44, 18);
            grpScan.Controls.Add(lblVal);

            _txtValue = new TextBox();
            _txtValue.Location = new Point(58, 25);
            _txtValue.Size = new Size(150, 24);
            _txtValue.KeyDown += OnValueKeyDown;
            grpScan.Controls.Add(_txtValue);

            Label lblType = new Label();
            lblType.Text = "Type:";
            lblType.Location = new Point(220, 28);
            lblType.Size = new Size(40, 18);
            grpScan.Controls.Add(lblType);

            _cboType = new ComboBox();
            _cboType.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboType.Location = new Point(260, 25);
            _cboType.Size = new Size(110, 24);
            _cboType.Items.AddRange(new object[] { "4 Bytes (Int32)", "Float", "8 Bytes (Int64)" });
            _cboType.SelectedIndex = 0;
            grpScan.Controls.Add(_cboType);

            Label lblFilter = new Label();
            lblFilter.Text = "Filter:";
            lblFilter.Location = new Point(384, 28);
            lblFilter.Size = new Size(42, 18);
            grpScan.Controls.Add(lblFilter);

            _cboFilter = new ComboBox();
            _cboFilter.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboFilter.Location = new Point(426, 25);
            _cboFilter.Size = new Size(150, 24);
            _cboFilter.Items.AddRange(new object[] {
                "Exact value", "Increased", "Decreased", "Changed", "Unchanged" });
            _cboFilter.SelectedIndex = 0;
            _cboFilter.SelectedIndexChanged += delegate { UpdateControlState(); };
            grpScan.Controls.Add(_cboFilter);

            _btnFirst = new Button();
            _btnFirst.Text = "First Scan";
            _btnFirst.Location = new Point(590, 24);
            _btnFirst.Size = new Size(92, 26);
            _btnFirst.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnFirst.Click += OnFirstScan;
            grpScan.Controls.Add(_btnFirst);

            _btnNext = new Button();
            _btnNext.Text = "Next Scan";
            _btnNext.Location = new Point(688, 24);
            _btnNext.Size = new Size(92, 26);
            _btnNext.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnNext.Click += OnNextScan;
            grpScan.Controls.Add(_btnNext);

            _btnNew = new Button();
            _btnNew.Text = "New";
            _btnNew.Location = new Point(786, 24);
            _btnNew.Size = new Size(62, 26);
            _btnNew.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnNew.Click += delegate { ResetScan(); };
            grpScan.Controls.Add(_btnNew);

            _chkAligned = new CheckBox();
            _chkAligned.Text = "Fast scan (4-byte aligned)";
            _chkAligned.Checked = true;
            _chkAligned.Location = new Point(12, 56);
            _chkAligned.Size = new Size(180, 22);
            grpScan.Controls.Add(_chkAligned);

            _chkMapped = new CheckBox();
            _chkMapped.Text = "Include mapped memory";
            _chkMapped.Checked = false;
            _chkMapped.Location = new Point(200, 56);
            _chkMapped.Size = new Size(170, 22);
            grpScan.Controls.Add(_chkMapped);

            _btnStop = new Button();
            _btnStop.Text = "Stop";
            _btnStop.Location = new Point(786, 55);
            _btnStop.Size = new Size(62, 26);
            _btnStop.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnStop.Click += delegate { if (_engine != null) _engine.Cancel = true; };
            grpScan.Controls.Add(_btnStop);

            _progress = new ProgressBar();
            _progress.Location = new Point(12, 86);
            _progress.Size = new Size(660, 16);
            _progress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _progress.Maximum = 1000;
            grpScan.Controls.Add(_progress);

            _lblFound = new Label();
            _lblFound.Text = "Found: 0";
            _lblFound.Location = new Point(680, 85);
            _lblFound.Size = new Size(168, 18);
            _lblFound.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            grpScan.Controls.Add(_lblFound);

            // ---------------- results / nearby tabs ----------------
            _tabs = new TabControl();
            _tabs.Location = new Point(10, 238);
            _tabs.Size = new Size(860, 212);
            _tabs.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                           AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_tabs);

            TabPage tabResults = new TabPage("Scan results");
            tabResults.UseVisualStyleBackColor = true;
            _tabs.TabPages.Add(tabResults);

            _lvResults = new ListView();
            _lvResults.Location = new Point(6, 6);
            _lvResults.Size = new Size(840, 172);
            _lvResults.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                                AnchorStyles.Left | AnchorStyles.Right;
            _lvResults.View = View.Details;
            _lvResults.FullRowSelect = true;
            _lvResults.GridLines = true;
            _lvResults.HideSelection = false;
            _lvResults.MultiSelect = false;
            // Virtual mode is mandatory: a first scan can return hundreds of
            // thousands of rows and any other mode locks the UI populating them.
            _lvResults.VirtualMode = true;
            _lvResults.VirtualListSize = 0;
            _lvResults.RetrieveVirtualItem += OnRetrieveVirtualItem;
            // Click, not double-click: the user asked for a single click to open the editor.
            _lvResults.MouseClick += OnResultClick;
            _lvResults.KeyDown += OnResultKeyDown;
            _lvResults.Columns.Add("Address", 160, HorizontalAlignment.Left);
            _lvResults.Columns.Add("Value", 140, HorizontalAlignment.Left);
            _lvResults.Columns.Add("Previous", 140, HorizontalAlignment.Left);
            tabResults.Controls.Add(_lvResults);

            Label lblHint = new Label();
            lblHint.Text = "Click a row to set its value.  Right-click to browse the memory around it.";
            lblHint.Location = new Point(6, 182);
            lblHint.Size = new Size(560, 18);
            lblHint.ForeColor = Color.DimGray;
            lblHint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            tabResults.Controls.Add(lblHint);

            BuildNearbyTab();
            BuildHexTab();

            // ---------------- saved / frozen table ----------------
            GroupBox grpFrozen = new GroupBox();
            grpFrozen.Text = "Saved addresses  -  click a row to change its value";
            grpFrozen.Location = new Point(10, 458);
            grpFrozen.Size = new Size(860, 162);
            grpFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(grpFrozen);

            _lvFrozen = new ListView();
            _lvFrozen.Location = new Point(10, 22);
            _lvFrozen.Size = new Size(840, 100);
            _lvFrozen.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                               AnchorStyles.Left | AnchorStyles.Right;
            _lvFrozen.View = View.Details;
            _lvFrozen.FullRowSelect = true;
            _lvFrozen.GridLines = true;
            _lvFrozen.HideSelection = false;
            _lvFrozen.MultiSelect = false;
            _lvFrozen.CheckBoxes = true;          // the checkbox is the freeze toggle
            _lvFrozen.Columns.Add("Freeze", 60, HorizontalAlignment.Left);
            _lvFrozen.Columns.Add("Address", 160, HorizontalAlignment.Left);
            _lvFrozen.Columns.Add("Type", 120, HorizontalAlignment.Left);
            _lvFrozen.Columns.Add("Value", 140, HorizontalAlignment.Left);
            _lvFrozen.Columns.Add("Current", 140, HorizontalAlignment.Left);
            _lvFrozen.MouseClick += OnFrozenClick;
            _lvFrozen.KeyDown += OnFrozenKeyDown;
            _lvFrozen.ItemChecked += OnFrozenItemChecked;
            grpFrozen.Controls.Add(_lvFrozen);

            _btnSaveFrozen = new Button();
            _btnSaveFrozen.Text = "Save";
            _btnSaveFrozen.Location = new Point(10, 128);
            _btnSaveFrozen.Size = new Size(70, 26);
            _btnSaveFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnSaveFrozen.Click += OnSaveAddresses;
            grpFrozen.Controls.Add(_btnSaveFrozen);

            _btnLoadFrozen = new Button();
            _btnLoadFrozen.Text = "Load";
            _btnLoadFrozen.Location = new Point(86, 128);
            _btnLoadFrozen.Size = new Size(70, 26);
            _btnLoadFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnLoadFrozen.Click += OnLoadAddresses;
            grpFrozen.Controls.Add(_btnLoadFrozen);

            _btnRemoveFrozen = new Button();
            _btnRemoveFrozen.Text = "Remove";
            _btnRemoveFrozen.Location = new Point(162, 128);
            _btnRemoveFrozen.Size = new Size(80, 26);
            _btnRemoveFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRemoveFrozen.Click += delegate { RemoveSelectedFrozen(); };
            grpFrozen.Controls.Add(_btnRemoveFrozen);

            _btnClearFrozen = new Button();
            _btnClearFrozen.Text = "Clear all";
            _btnClearFrozen.Location = new Point(248, 128);
            _btnClearFrozen.Size = new Size(80, 26);
            _btnClearFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnClearFrozen.Click += delegate { _frozen.Clear(); RebuildFrozenList(); AutoSaveAddresses(); };
            grpFrozen.Controls.Add(_btnClearFrozen);

            Label hint = new Label();
            hint.Text = "Tick Freeze to keep re-writing a value.  Save/Load writes these addresses to disk.";
            hint.Location = new Point(336, 133);
            hint.Size = new Size(510, 18);
            hint.ForeColor = Color.DimGray;
            hint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            grpFrozen.Controls.Add(hint);

            // ---------------- timers ----------------
            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = 500;
            _refreshTimer.Tick += OnRefreshTick;
            _refreshTimer.Start();

            _freezeTimer = new System.Windows.Forms.Timer();
            _freezeTimer.Interval = 100;
            _freezeTimer.Tick += OnFreezeTick;
            _freezeTimer.Start();

            AcceptButton = null;
        }

        /// <summary>
        /// The "Nearby values" tab: a window of memory either side of one address.
        /// Related values are usually neighbours in a struct -- ammo next to max-ammo,
        /// HP next to max-HP -- so this is how you find the rest of a record once a
        /// scan has pinned down one field of it.
        /// </summary>
        private void BuildNearbyTab()
        {
            _tabNearby = new TabPage("Nearby values");
            _tabNearby.UseVisualStyleBackColor = true;
            _tabs.TabPages.Add(_tabNearby);

            Label lblAddr = new Label();
            lblAddr.Text = "Address:";
            lblAddr.Location = new Point(8, 12);
            lblAddr.Size = new Size(58, 18);
            _tabNearby.Controls.Add(lblAddr);

            _txtNearbyAddress = new TextBox();
            _txtNearbyAddress.Location = new Point(66, 9);
            _txtNearbyAddress.Size = new Size(130, 24);
            _txtNearbyAddress.Font = new Font(FontFamily.GenericMonospace, 9f);
            _txtNearbyAddress.KeyDown += OnNearbyAddressKeyDown;
            _tabNearby.Controls.Add(_txtNearbyAddress);

            Label lblType = new Label();
            lblType.Text = "Type:";
            lblType.Location = new Point(208, 12);
            lblType.Size = new Size(38, 18);
            _tabNearby.Controls.Add(lblType);

            _cboNearbyType = new ComboBox();
            _cboNearbyType.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboNearbyType.Location = new Point(246, 9);
            _cboNearbyType.Size = new Size(110, 24);
            _cboNearbyType.Items.AddRange(new object[] { "4 Bytes (Int32)", "Float", "8 Bytes (Int64)" });
            _cboNearbyType.SelectedIndex = 0;
            _cboNearbyType.SelectedIndexChanged += OnNearbyTypeChanged;
            _tabNearby.Controls.Add(_cboNearbyType);

            Label lblSpan = new Label();
            lblSpan.Text = "Range:";
            lblSpan.Location = new Point(368, 12);
            lblSpan.Size = new Size(46, 18);
            _tabNearby.Controls.Add(lblSpan);

            _cboNearbySpan = new ComboBox();
            _cboNearbySpan.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboNearbySpan.Location = new Point(414, 9);
            _cboNearbySpan.Size = new Size(120, 24);
            _cboNearbySpan.Items.AddRange(new object[] {
                "+/- 16 slots", "+/- 64 slots", "+/- 256 slots" });
            _cboNearbySpan.SelectedIndex = 1;
            _cboNearbySpan.SelectedIndexChanged += delegate { if (_nearbyBase >= 0) LoadNearby(); };
            _tabNearby.Controls.Add(_cboNearbySpan);

            _btnNearbyGo = new Button();
            _btnNearbyGo.Text = "Go";
            _btnNearbyGo.Location = new Point(544, 8);
            _btnNearbyGo.Size = new Size(64, 26);
            _btnNearbyGo.Click += delegate { GoToTypedAddress(); };
            _tabNearby.Controls.Add(_btnNearbyGo);

            _lblNearbyStatus = new Label();
            _lblNearbyStatus.Text = "No address loaded.";
            _lblNearbyStatus.Location = new Point(616, 13);
            _lblNearbyStatus.Size = new Size(230, 18);
            _lblNearbyStatus.ForeColor = Color.DimGray;
            _lblNearbyStatus.AutoEllipsis = true;
            _lblNearbyStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _tabNearby.Controls.Add(_lblNearbyStatus);

            _lvNearby = new ListView();
            _lvNearby.Location = new Point(6, 40);
            _lvNearby.Size = new Size(840, 138);
            _lvNearby.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                               AnchorStyles.Left | AnchorStyles.Right;
            _lvNearby.View = View.Details;
            _lvNearby.FullRowSelect = true;
            _lvNearby.GridLines = true;
            _lvNearby.HideSelection = false;
            _lvNearby.MultiSelect = false;
            _lvNearby.Scrollable = true;
            // Same reasoning as the results list: +/- 256 slots is 513 rows, and
            // virtual mode keeps the per-tick re-read cheap.
            _lvNearby.VirtualMode = true;
            _lvNearby.VirtualListSize = 0;
            _lvNearby.RetrieveVirtualItem += OnRetrieveNearbyItem;
            _lvNearby.MouseClick += OnNearbyClick;
            _lvNearby.KeyDown += OnNearbyKeyDown;
            _lvNearby.Columns.Add("Offset", 90, HorizontalAlignment.Right);
            _lvNearby.Columns.Add("Address", 150, HorizontalAlignment.Left);
            _lvNearby.Columns.Add("Value", 140, HorizontalAlignment.Left);
            _lvNearby.Columns.Add("Hex", 150, HorizontalAlignment.Left);
            _tabNearby.Controls.Add(_lvNearby);

            Label hint = new Label();
            hint.Text = "Click a row to write that value.  " +
                        "Right-click a scan result or saved address to browse around it.";
            hint.Location = new Point(6, 182);
            hint.Size = new Size(600, 18);
            hint.ForeColor = Color.DimGray;
            hint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _tabNearby.Controls.Add(hint);
        }

        private void BuildHexTab()
        {
            _tabHex = new TabPage("Nearby hex viewer");
            _tabHex.UseVisualStyleBackColor = true;
            _tabs.TabPages.Add(_tabHex);

            Label lblAddr = new Label();
            lblAddr.Text = "Address:";
            lblAddr.Location = new Point(8, 12);
            lblAddr.Size = new Size(58, 18);
            _tabHex.Controls.Add(lblAddr);

            _txtHexAddress = new TextBox();
            _txtHexAddress.Location = new Point(66, 9);
            _txtHexAddress.Size = new Size(130, 24);
            _txtHexAddress.Font = new Font(FontFamily.GenericMonospace, 9f);
            _txtHexAddress.KeyDown += OnHexAddressKeyDown;
            _tabHex.Controls.Add(_txtHexAddress);

            Label lblRange = new Label();
            lblRange.Text = "Rows:";
            lblRange.Location = new Point(208, 12);
            lblRange.Size = new Size(38, 18);
            _tabHex.Controls.Add(lblRange);

            _cboHexRange = new ComboBox();
            _cboHexRange.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboHexRange.Location = new Point(246, 9);
            _cboHexRange.Size = new Size(90, 24);
            _cboHexRange.Items.AddRange(new object[] { "16 rows", "32 rows", "64 rows" });
            _cboHexRange.SelectedIndex = 1;
            _cboHexRange.SelectedIndexChanged += delegate { if (_hexBase >= 0) LoadHex(); };
            _tabHex.Controls.Add(_cboHexRange);

            Label lblRowSize = new Label();
            lblRowSize.Text = "Cells:";
            lblRowSize.Location = new Point(346, 12);
            lblRowSize.Size = new Size(38, 18);
            _tabHex.Controls.Add(lblRowSize);

            _cboHexRowSize = new ComboBox();
            _cboHexRowSize.DropDownStyle = ComboBoxStyle.DropDownList;
            _cboHexRowSize.Location = new Point(384, 9);
            _cboHexRowSize.Size = new Size(70, 24);
            _cboHexRowSize.Items.AddRange(new object[] { "8", "16" });
            _cboHexRowSize.SelectedIndex = 1;
            _cboHexRowSize.SelectedIndexChanged += delegate { if (_hexBase >= 0) LoadHex(); };
            _tabHex.Controls.Add(_cboHexRowSize);

            _btnHexGo = new Button();
            _btnHexGo.Text = "Go";
            _btnHexGo.Location = new Point(464, 8);
            _btnHexGo.Size = new Size(64, 26);
            _btnHexGo.Click += delegate { GoToTypedHexAddress(); };
            _tabHex.Controls.Add(_btnHexGo);

            _lblHexStatus = new Label();
            _lblHexStatus.Text = "No address loaded.";
            _lblHexStatus.Location = new Point(536, 13);
            _lblHexStatus.Size = new Size(230, 18);
            _lblHexStatus.ForeColor = Color.DimGray;
            _lblHexStatus.AutoEllipsis = true;
            _lblHexStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _tabHex.Controls.Add(_lblHexStatus);

            _lvHex = new ListView();
            _lvHex.Location = new Point(6, 40);
            _lvHex.Size = new Size(840, 138);
            _lvHex.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                            AnchorStyles.Left | AnchorStyles.Right;
            _lvHex.View = View.Details;
            _lvHex.FullRowSelect = true;
            _lvHex.GridLines = true;
            _lvHex.HideSelection = false;
            _lvHex.MultiSelect = false;
            _lvHex.Scrollable = true;
            _lvHex.Font = new Font(FontFamily.GenericMonospace, 9f);
            // Virtual mode keeps the per-tick re-read cheap at 64 rows.
            _lvHex.VirtualMode = true;
            _lvHex.VirtualListSize = 0;
            _lvHex.RetrieveVirtualItem += OnRetrieveHexItem;
            _lvHex.Columns.Add("Address", 90, HorizontalAlignment.Left);
            _lvHex.Columns.Add("Hex", 380, HorizontalAlignment.Left);
            _lvHex.Columns.Add("ASCII", 160, HorizontalAlignment.Left);
            _tabHex.Controls.Add(_lvHex);

            Label hint = new Label();
            hint.Text = "Raw byte dump around the address.  " +
                        "Right-click a row in \"Nearby values\" to open here.";
            hint.Location = new Point(6, 182);
            hint.Size = new Size(600, 18);
            hint.ForeColor = Color.DimGray;
            hint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _tabHex.Controls.Add(hint);
        }

        // =================================================================
        // Process attach
        // =================================================================

        /// <summary>
        /// Games are windowed, user-session processes. Service and system processes are
        /// hidden by default so the list is short enough to be useful -- a typical machine
        /// runs a couple of hundred of them and none are plausible scan targets.
        /// </summary>
        private void RefreshProcessList()
        {
            int keepPid = -1;
            ProcessEntry selected = _cboProcess.SelectedItem as ProcessEntry;
            if (selected != null) keepPid = selected.Pid;

            bool showServices = _chkShowServices.Checked;
            int self = Process.GetCurrentProcess().Id;

            // Ask the SCM once per refresh rather than per process.
            System.Collections.Generic.HashSet<int> servicePids = Native.GetServiceProcessIds();

            List<ProcessEntry> entries = new List<ProcessEntry>();
            Process[] all = Process.GetProcesses();

            for (int i = 0; i < all.Length; i++)
            {
                Process p = all[i];
                try
                {
                    if (p.Id == self || p.Id == 0 || p.Id == 4) continue;   // us, Idle, System

                    ProcessEntry entry = new ProcessEntry();
                    entry.Pid = p.Id;
                    entry.Name = p.ProcessName;
                    entry.IsService = servicePids.Contains(p.Id) || Native.IsServiceSession(p.Id);

                    if (!showServices && entry.IsService) continue;

                    // MainWindowHandle throws for some protected processes; a process we
                    // cannot even query is not one we can scan, so treat it as window-less.
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            entry.WindowTitle = p.MainWindowTitle;
                            // A title-bar caption, not just any window handle: explorer owns
                            // the desktop and is large, so a handle alone would float it
                            // above the actual game.
                            entry.HasWindow = !string.IsNullOrEmpty(entry.WindowTitle);
                        }
                    }
                    catch
                    {
                        entry.HasWindow = false;
                    }

                    try { entry.WorkingSet = p.WorkingSet64; }
                    catch { entry.WorkingSet = 0; }

                    entries.Add(entry);
                }
                catch
                {
                    // process died between enumeration and access -- skip it
                }
            }

            // Windowed apps first (the game is almost always one), then biggest first:
            // memory size is a decent proxy for "the thing actually running a game".
            entries.Sort(delegate (ProcessEntry a, ProcessEntry b)
            {
                if (a.HasWindow != b.HasWindow) return a.HasWindow ? -1 : 1;
                if (a.WorkingSet != b.WorkingSet) return b.WorkingSet.CompareTo(a.WorkingSet);
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            _cboProcess.BeginUpdate();
            try
            {
                _cboProcess.Items.Clear();
                for (int i = 0; i < entries.Count; i++) _cboProcess.Items.Add(entries[i]);

                // Keep the previous selection across a refresh where possible.
                int restore = 0;
                if (keepPid >= 0)
                {
                    for (int i = 0; i < entries.Count; i++)
                        if (entries[i].Pid == keepPid) { restore = i; break; }
                }
                if (_cboProcess.Items.Count > 0) _cboProcess.SelectedIndex = restore;
            }
            finally
            {
                _cboProcess.EndUpdate();
            }
        }

        private void OnAttach(object sender, EventArgs e)
        {
            if (_scanning) return;

            ProcessEntry entry = _cboProcess.SelectedItem as ProcessEntry;
            if (entry == null)
            {
                MessageBox.Show(this, "Select a process first.", "Game Master",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                _mem.Attach(entry.Pid);
                ResetScan();

                // Restore any addresses saved for this process in a previous
                // session. Silent if there is nothing to restore.
                int before = _frozen.Count;
                AutoLoadAddresses();
                int restored = _frozen.Count - before;

                string status = string.Format("Attached to {0} (pid {1}), {2}{3}.",
                                                _mem.ProcessName, _mem.Pid,
                                                _mem.Is32Bit ? "32-bit" : "64-bit",
                                                entry.IsService ? " service process" : " process");
                if (restored > 0)
                    status += string.Format("  Restored {0} saved address(es).", restored);
                _lblStatus.Text = status;
                _lblStatus.ForeColor = Color.DarkGreen;
            }
            catch (Exception ex)
            {
                _mem.Detach();
                _lblStatus.Text = "Not attached.";
                _lblStatus.ForeColor = Color.Firebrick;

                string message = ex.Message;
                if (entry.IsService)
                    message += "\r\n\r\nThis is a session 0 service process. Even elevated, " +
                               "protected services (anti-malware, LSA, and similar) refuse to open.";

                MessageBox.Show(this, message, "Attach failed",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateControlState();
        }

        // =================================================================
        // Scanning
        // =================================================================

        private ScanType SelectedType
        {
            get
            {
                switch (_cboType.SelectedIndex)
                {
                    case 1:  return ScanType.Float;
                    case 2:  return ScanType.Int64;
                    default: return ScanType.Int32;
                }
            }
        }

        private ScanFilter SelectedFilter
        {
            get { return (ScanFilter)_cboFilter.SelectedIndex; }
        }

        private void OnValueKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (!_hasFirstScan) OnFirstScan(sender, EventArgs.Empty);
            else OnNextScan(sender, EventArgs.Empty);
        }

        private bool EnsureAttached()
        {
            if (!_mem.IsAttached)
            {
                MessageBox.Show(this, "Attach to a process first.", "Game Master",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (!_mem.IsAlive())
            {
                MessageBox.Show(this, "The target process has exited.", "Game Master",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                DetachDead();
                return false;
            }
            return true;
        }

        /// <summary>True when the value box holds a comma-separated list (an array scan).</summary>
        private bool IsArrayInput(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.IndexOf(',') >= 0;
        }

        private void DetachDead()
        {
            _mem.Detach();
            ResetScan();
            _lblStatus.Text = "Not attached (target exited).";
            _lblStatus.ForeColor = Color.Firebrick;
            UpdateControlState();
        }

        private void OnFirstScan(object sender, EventArgs e)
        {
            if (_scanning || !EnsureAttached()) return;

            ScanType type = SelectedType;
            byte[][] targets;
            if (!ScanEngine.TryParseMulti(type, _txtValue.Text, out targets))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(type) +
                                      " value to scan for.\r\nTo scan for an array of " +
                                      "values, separate them with commas, e.g.  10, 20, 30",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtValue.Focus();
                return;
            }

            bool aligned = _chkAligned.Checked;
            bool mapped = _chkMapped.Checked;
            _resultType = type;

            StartScan(delegate
            {
                return _engine.FirstScan(type, targets, aligned, mapped);
            });
        }

        private void OnNextScan(object sender, EventArgs e)
        {
            if (_scanning || !EnsureAttached()) return;
            if (!_hasFirstScan || _results == null)
            {
                MessageBox.Show(this, "Run a First Scan before filtering.", "Game Master",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            ScanFilter filter = SelectedFilter;
            byte[][] targets = null;
            if (filter == ScanFilter.Exact &&
                !ScanEngine.TryParseMulti(_resultType, _txtValue.Text, out targets))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(_resultType) +
                                      " value, or pick a filter such as Increased.\r\n" +
                                      "To scan for an array, separate values with commas, e.g.  10, 20, 30",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtValue.Focus();
                return;
            }

            ScanResults prev = _results;
            ScanType type = _resultType;

            StartScan(delegate
            {
                return _engine.NextScan(prev, type, filter, targets);
            });
        }

        private delegate ScanResults ScanWork();

        private void StartScan(ScanWork work)
        {
            _scanning = true;
            _progress.Value = 0;
            UpdateControlState();

            _engine = new ScanEngine(_mem);
            _engine.Progress = OnScanProgress;

            _worker = new Thread(delegate ()
            {
                ScanResults produced = null;
                Exception error = null;
                try
                {
                    produced = work();
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                ScanResults captured = produced;
                Exception capturedError = error;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        FinishScan(captured, capturedError);
                    });
                }
                catch (InvalidOperationException)
                {
                    // form closed mid-scan; nothing to update
                }
            });
            _worker.IsBackground = true;
            _worker.Start();
        }

        private void FinishScan(ScanResults produced, Exception error)
        {
            _scanning = false;
            _worker = null;
            _progress.Value = _progress.Maximum;

            if (error != null)
            {
                MessageBox.Show(this, error.Message, "Scan failed",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (produced != null)
            {
                _results = produced;
                _hasFirstScan = true;
                UpdateResultsView();
            }

            UpdateControlState();
        }

        private void OnScanProgress(long done, long total)
        {
            // Called from the worker thread.
            if (!IsHandleCreated || IsDisposed) return;
            int value = total > 0 ? (int)(done * 1000L / total) : 0;
            if (value < 0) value = 0;
            if (value > 1000) value = 1000;

            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (!IsDisposed && _progress.Value != value) _progress.Value = value;
                });
            }
            catch (InvalidOperationException)
            {
                // form is going away
            }
        }

        private void ResetScan()
        {
            if (_engine != null) _engine.Cancel = true;
            _results = null;
            _hasFirstScan = false;
            // Saved addresses deliberately survive a New Scan -- they are the payoff
            // of the previous search and are still valid until the game restarts.
            _cboFilter.SelectedIndex = 0;
            _progress.Value = 0;
            UpdateResultsView();
            UpdateControlState();
        }

        private void UpdateResultsView()
        {
            int total = _results != null ? _results.Count : 0;
            int shown = Math.Min(total, MaxDisplayed);

            _lvResults.VirtualListSize = shown;
            _lvResults.Invalidate();

            string text = "Found: " + total.ToString("N0", CultureInfo.InvariantCulture);
            if (total > shown)
                text += string.Format(" (showing {0:N0})", shown);
            if (_engine != null && _engine.Truncated)
                text += " [capped]";
            _lblFound.Text = text;
        }

        private void UpdateControlState()
        {
            bool attached = _mem.IsAttached;
            bool idle = !_scanning;

            _btnAttach.Enabled = idle;
            _btnRefresh.Enabled = idle;
            _cboProcess.Enabled = idle;
            _chkShowServices.Enabled = idle;
            _cboType.Enabled = idle && !_hasFirstScan;   // type is fixed once results exist
            _chkAligned.Enabled = idle && !_hasFirstScan;
            _chkMapped.Enabled = idle && !_hasFirstScan;
            _cboFilter.Enabled = idle && _hasFirstScan;
            _btnFirst.Enabled = idle && attached;
            _btnNext.Enabled = idle && attached && _hasFirstScan;
            _btnNew.Enabled = idle;
            _btnStop.Enabled = _scanning;

            // Array scans only support the Exact filter; the relative filters compare a
            // single element, which is meaningless once the result set holds arrays.
            bool isArrayScan = _results != null && _results.ArrayLength > 1;
            if (isArrayScan && SelectedFilter != ScanFilter.Exact)
                _cboFilter.SelectedIndex = 0;

            // Relative filters do not need a typed value.
            bool needsValue = !_hasFirstScan || SelectedFilter == ScanFilter.Exact;
            _txtValue.Enabled = idle && needsValue;
            _cboFilter.Enabled = idle && _hasFirstScan && !isArrayScan;

            _lvFrozen.Enabled = attached;
            _btnSaveFrozen.Enabled = attached;
            _btnLoadFrozen.Enabled = attached;
            _btnRemoveFrozen.Enabled = _frozen.Count > 0;
            _btnClearFrozen.Enabled = _frozen.Count > 0;
        }

        private static string TypeName(ScanType t)
        {
            switch (t)
            {
                case ScanType.Float: return "float";
                case ScanType.Int64: return "64-bit integer";
                default: return "32-bit integer";
            }
        }

        // =================================================================
        // Results list (virtual)
        // =================================================================

        private readonly byte[] _cellBuf = new byte[8];

        private void OnRetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (_results == null || e.ItemIndex >= _results.Count)
            {
                e.Item = new ListViewItem("");
                return;
            }

            int size = _results.ValueSize;
            long address = _results.Addresses[e.ItemIndex];
            string previous = ScanEngine.Format(_resultType, _results.Values, e.ItemIndex * size);

            string current = "??";
            if (_mem.IsAttached && _mem.TryReadValue(address, _cellBuf, size))
                current = ScanEngine.Format(_resultType, _cellBuf, 0);

            ListViewItem item = new ListViewItem(FormatAddress(address));
            item.SubItems.Add(current);
            item.SubItems.Add(previous);
            if (FindFrozen(address) != null) item.BackColor = Color.LightGoldenrodYellow;
            e.Item = item;
        }

        private static string FormatAddress(long address)
        {
            return address.ToString("X").PadLeft(8, '0');
        }

        private void OnResultClick(object sender, MouseEventArgs e)
        {
            ListViewHitTestInfo hit = _lvResults.HitTest(e.Location);
            if (hit.Item == null) return;

            if (e.Button == MouseButtons.Right)
            {
                if (_results == null || hit.Item.Index >= _results.Count) return;
                ShowNearby(_results.Addresses[hit.Item.Index], _resultType);
                return;
            }

            if (e.Button != MouseButtons.Left) return;
            EditResult(hit.Item.Index);
        }

        private void OnResultKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (_lvResults.SelectedIndices.Count > 0)
                EditResult(_lvResults.SelectedIndices[0]);
        }

        /// <summary>
        /// Click on a scan result: prompt for a new value, write it, and move the
        /// address into the saved table.
        /// </summary>
        private void EditResult(int index)
        {
            if (_results == null || index < 0 || index >= _results.Count) return;
            if (!EnsureAttached()) return;

            long address = _results.Addresses[index];
            int size = _results.ValueSize;

            string current = _mem.TryReadValue(address, _cellBuf, size)
                                 ? ScanEngine.Format(_resultType, _cellBuf, 0)
                                 : "";

            FrozenEntry existing = FindFrozen(address);
            bool freeze = existing != null && existing.Frozen;

            using (ValueDialog dlg = new ValueDialog(_mem, address, _resultType, current, freeze))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ApplyValue(address, _resultType, dlg.Data, dlg.Text2, dlg.Freeze);
            }
            _lvResults.Invalidate();
        }

        /// <summary>
        /// Writes a value and records the address in the saved table. Shared by the
        /// results list and by re-editing an already-saved entry.
        /// </summary>
        private void ApplyValue(long address, ScanType type, byte[] data, string text, bool freeze)
        {
            if (!_mem.Write(address, data))
            {
                MessageBox.Show(this, "Write failed at " + FormatAddress(address) +
                                      ". The page may be protected or no longer mapped.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            FrozenEntry entry = FindFrozen(address);
            if (entry == null)
            {
                entry = new FrozenEntry();
                entry.Address = address;
                _frozen.Add(entry);
            }
            entry.Type = type;
            entry.Data = data;
            entry.Text = text;
            entry.Frozen = freeze;

            RebuildFrozenList();
            AutoSaveAddresses();
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (_scanning || !_mem.IsAttached) return;

            if (_results != null && _lvResults.VirtualListSize > 0 &&
                _tabs.SelectedIndex == 0)
            {
                // Repaint only what is on screen; RetrieveVirtualItem re-reads those rows.
                try
                {
                    int top = _lvResults.TopItem != null ? _lvResults.TopItem.Index : 0;
                    int perPage = Math.Max(1, _lvResults.ClientSize.Height /
                                              Math.Max(1, _lvResults.TopItem != null
                                                              ? _lvResults.TopItem.Bounds.Height : 18));
                    int last = Math.Min(_lvResults.VirtualListSize - 1, top + perPage + 1);
                    if (last >= top) _lvResults.RedrawItems(top, last, true);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // list shrank under us between the bounds check and the redraw
                }
            }

            RefreshNearbyValues();
            RefreshHexValues();

            // Runs even with no scan results: saved addresses outlive a New Scan.
            RefreshFrozenValues();
        }

        // =================================================================
        // Nearby values tab
        // =================================================================

        private ScanType NearbyType
        {
            get
            {
                switch (_cboNearbyType.SelectedIndex)
                {
                    case 1:  return ScanType.Float;
                    case 2:  return ScanType.Int64;
                    default: return ScanType.Int32;
                }
            }
        }

        private int NearbyRadius
        {
            get
            {
                switch (_cboNearbySpan.SelectedIndex)
                {
                    case 0:  return 16;
                    case 2:  return 256;
                    default: return 64;
                }
            }
        }

        /// <summary>Points the tab at an address and switches to it.</summary>
        private void ShowNearby(long address, ScanType type)
        {
            _nearbyBase = address;
            _txtNearbyAddress.Text = FormatAddress(address);

            _cboNearbyType.SelectedIndexChanged -= OnNearbyTypeChanged;
            _cboNearbyType.SelectedIndex = type == ScanType.Float ? 1
                                         : type == ScanType.Int64 ? 2 : 0;
            _cboNearbyType.SelectedIndexChanged += OnNearbyTypeChanged;

            // Switch first: EnsureVisible cannot scroll a list on a tab page that has
            // never been shown, because it has no laid-out viewport yet.
            _tabs.SelectedTab = _tabNearby;
            LoadNearby();
        }

        private void OnNearbyTypeChanged(object sender, EventArgs e)
        {
            if (_nearbyBase >= 0) LoadNearby();
        }

        private void OnNearbyAddressKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            GoToTypedAddress();
        }

        private void GoToTypedAddress()
        {
            string text = _txtNearbyAddress.Text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text.Substring(2);

            long address;
            if (text.Length == 0 ||
                !long.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address))
            {
                MessageBox.Show(this, "Enter an address in hex, for example 20E0B000.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtNearbyAddress.Focus();
                _txtNearbyAddress.SelectAll();
                return;
            }

            _nearbyBase = address;
            LoadNearby();
        }

        /// <summary>
        /// Recomputes the visible window around the base address. Rows are aligned to the
        /// base rather than to an absolute boundary, so the base address always lands on
        /// offset 0 whatever its alignment.
        /// </summary>
        private void LoadNearby()
        {
            if (_nearbyBase < 0) return;

            _nearbyType = NearbyType;
            int size = ScanEngine.SizeOf(_nearbyType);
            int radius = NearbyRadius;

            long start = _nearbyBase - (long)radius * size;
            if (start < 0) start = _nearbyBase % size;   // keep alignment relative to the base

            _nearbyStart = start;
            _nearbyCount = radius * 2 + 1;

            _lvNearby.VirtualListSize = _nearbyCount;
            _lvNearby.Invalidate();

            if (!_mem.IsAttached)
            {
                _lblNearbyStatus.Text = "Not attached.";
                return;
            }
            _lblNearbyStatus.Text = string.Format("{0} slots around {1}",
                                                  _nearbyCount, FormatAddress(_nearbyBase));

            ScrollNearbyToBase(radius);
        }

        /// <summary>
        /// Scrolls so the browsed address sits a few rows down rather than at the very top,
        /// which is what makes the slots *before* it visible -- the ones holding the earlier
        /// fields of the same record. Scrolling to the far end first forces the list to
        /// scroll back up, leaving the target row near the top of the viewport.
        /// </summary>
        private void ScrollNearbyToBase(int center)
        {
            if (center < 0 || center >= _lvNearby.VirtualListSize) return;

            // EnsureVisible is a no-op until the control has a laid-out viewport, which is
            // not the case when the tab is populated before it has ever been shown. Post
            // the scroll so it runs once the message loop has sized the list.
            MethodInvoker scroll = delegate
            {
                if (_lvNearby.IsDisposed || center >= _lvNearby.VirtualListSize) return;
                try
                {
                    _lvNearby.EnsureVisible(_lvNearby.VirtualListSize - 1);
                    _lvNearby.EnsureVisible(Math.Max(0, center - 4));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // list resized under us; harmless
                }
            };

            if (_lvNearby.IsHandleCreated) BeginInvoke(scroll);
            else scroll();
        }

        private readonly byte[] _nearbyBuf = new byte[8];

        private void OnRetrieveNearbyItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            int size = ScanEngine.SizeOf(_nearbyType);
            long address = _nearbyStart + (long)e.ItemIndex * size;
            long offset = address - _nearbyBase;

            string value = "??";
            string hex = "";
            if (_mem.IsAttached && _mem.TryReadValue(address, _nearbyBuf, size))
            {
                value = ScanEngine.Format(_nearbyType, _nearbyBuf, 0);
                hex = BitConverter.ToString(_nearbyBuf, 0, size).Replace('-', ' ');
            }

            ListViewItem item = new ListViewItem(
                (offset >= 0 ? "+" : "-") + Math.Abs(offset).ToString());
            item.SubItems.Add(FormatAddress(address));
            item.SubItems.Add(value);
            item.SubItems.Add(hex);

            if (offset == 0)
            {
                item.BackColor = Color.LightSteelBlue;   // the address you came from
                item.Font = new Font(_lvNearby.Font, FontStyle.Bold);
            }
            else if (FindFrozen(address) != null)
            {
                item.BackColor = Color.LightGoldenrodYellow;
            }
            e.Item = item;
        }

        private void OnNearbyClick(object sender, MouseEventArgs e)
        {
            ListViewHitTestInfo hit = _lvNearby.HitTest(e.Location);
            if (hit.Item == null) return;

            if (e.Button == MouseButtons.Right)
            {
                int size = ScanEngine.SizeOf(_nearbyType);
                long address = _nearbyStart + (long)hit.Item.Index * size;
                ShowHex(address);
                return;
            }

            if (e.Button != MouseButtons.Left) return;
            EditNearby(hit.Item.Index);
        }

        private void OnNearbyKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (_lvNearby.SelectedIndices.Count > 0)
                EditNearby(_lvNearby.SelectedIndices[0]);
        }

        private void EditNearby(int index)
        {
            if (index < 0 || index >= _nearbyCount) return;
            if (!EnsureAttached()) return;

            int size = ScanEngine.SizeOf(_nearbyType);
            long address = _nearbyStart + (long)index * size;

            string current = _mem.TryReadValue(address, _nearbyBuf, size)
                                 ? ScanEngine.Format(_nearbyType, _nearbyBuf, 0)
                                 : "";

            FrozenEntry existing = FindFrozen(address);
            bool freeze = existing != null && existing.Frozen;

            using (ValueDialog dlg = new ValueDialog(_mem, address, _nearbyType, current, freeze))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ApplyValue(address, _nearbyType, dlg.Data, dlg.Text2, dlg.Freeze);
            }
            _lvNearby.Invalidate();
        }

        /// <summary>Re-reads only the rows on screen, like the results list.</summary>
        private void RefreshNearbyValues()
        {
            if (_nearbyBase < 0 || !_mem.IsAttached) return;
            if (_lvNearby.VirtualListSize == 0) return;
            if (_tabs.SelectedTab != _tabNearby) return;   // not visible; skip the reads

            try
            {
                int top = _lvNearby.TopItem != null ? _lvNearby.TopItem.Index : 0;
                int rowHeight = _lvNearby.TopItem != null && _lvNearby.TopItem.Bounds.Height > 0
                                    ? _lvNearby.TopItem.Bounds.Height : 18;
                int perPage = Math.Max(1, _lvNearby.ClientSize.Height / rowHeight);
                int last = Math.Min(_lvNearby.VirtualListSize - 1, top + perPage + 1);
                if (last >= top) _lvNearby.RedrawItems(top, last, true);
            }
            catch (ArgumentOutOfRangeException)
            {
                // list shrank under us between the bounds check and the redraw
            }
        }

        // =================================================================
        // Nearby hex viewer tab
        // =================================================================

        /// <summary>Bytes per row in the hex dump -- 8 or 16, chosen by the Cells selector.</summary>
        private int HexRowSize
        {
            get { return _cboHexRowSize.SelectedIndex == 0 ? 8 : 16; }
        }

        private int HexRowCount
        {
            get
            {
                switch (_cboHexRange.SelectedIndex)
                {
                    case 0:  return 16;
                    case 2:  return 64;
                    default: return 32;
                }
            }
        }

        /// <summary>Points the hex viewer at an address and switches to it.</summary>
        private void ShowHex(long address)
        {
            _hexBase = address;
            _txtHexAddress.Text = FormatAddress(address);

            // Switch first: EnsureVisible cannot scroll a list on a tab page that has
            // never been shown, because it has no laid-out viewport yet.
            _tabs.SelectedTab = _tabHex;
            LoadHex();
        }

        private void OnHexAddressKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            GoToTypedHexAddress();
        }

        private void GoToTypedHexAddress()
        {
            string text = _txtHexAddress.Text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text.Substring(2);

            long address;
            if (text.Length == 0 ||
                !long.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address))
            {
                MessageBox.Show(this, "Enter an address in hex, for example 20E0B000.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtHexAddress.Focus();
                _txtHexAddress.SelectAll();
                return;
            }

            _hexBase = address;
            LoadHex();
        }

        /// <summary>
        /// Recomputes the visible window around the base address. The window is centred on
        /// the base address so there are roughly equal bytes above and below it.
        /// </summary>
        private void LoadHex()
        {
            if (_hexBase < 0) return;

            int rows = HexRowCount;
            int bytes = rows * HexRowSize;

            _hexStart = _hexBase - (long)(rows / 2) * HexRowSize;
            if (_hexStart < 0) _hexStart = 0;
            _hexRows = rows;

            // Cache the whole window up front; each row renders from this buffer.
            _hexBuf = new byte[bytes];
            if (_mem.IsAttached)
            {
                int read = _mem.Read(_hexStart, _hexBuf, bytes);
                if (read < bytes)
                {
                    // Near the end of the address space -- trim trailing rows that are
                    // entirely unreadable so we don't render empty rows.
                    Array.Resize(ref _hexBuf, read);
                    _hexRows = Math.Max(1, read / HexRowSize);
                }
            }

            _lvHex.VirtualListSize = _hexRows;
            _lvHex.Invalidate();

            if (!_mem.IsAttached)
            {
                _lblHexStatus.Text = "Not attached.";
                return;
            }
            _lblHexStatus.Text = string.Format("{0} bytes around {1}",
                                               bytes, FormatAddress(_hexBase));

            ScrollHexToBase();
        }

        /// <summary>
        /// Scrolls so the row holding the base address sits a few rows down rather than at
        /// the very top, so the bytes before it are visible.
        /// </summary>
        private void ScrollHexToBase()
        {
            int baseRow = (int)((_hexBase - _hexStart) / HexRowSize);
            if (baseRow < 0 || baseRow >= _lvHex.VirtualListSize) return;

            int center = baseRow;
            MethodInvoker scroll = delegate
            {
                if (_lvHex.IsDisposed || center >= _lvHex.VirtualListSize) return;
                try
                {
                    _lvHex.EnsureVisible(_lvHex.VirtualListSize - 1);
                    _lvHex.EnsureVisible(Math.Max(0, center - 4));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // list resized under us; harmless
                }
            };

            if (_lvHex.IsHandleCreated) BeginInvoke(scroll);
            else scroll();
        }

        private void OnRetrieveHexItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            long address = _hexStart + (long)e.ItemIndex * HexRowSize;
            int offset = e.ItemIndex * HexRowSize;
            int len = Math.Min(HexRowSize, _hexBuf.Length - offset);

            string hex;
            string ascii;
            if (len > 0)
            {
                hex = BitConverter.ToString(_hexBuf, offset, len).Replace('-', ' ');
                // Pad the hex column to a fixed width so the ASCII column lines up even
                // on the last (possibly short) row.
                hex = hex.PadRight(HexRowSize * 3 - 1);
                ascii = ToPrintableAscii(_hexBuf, offset, len);
            }
            else
            {
                hex = "";
                ascii = "";
            }

            ListViewItem item = new ListViewItem(FormatAddress(address));
            item.SubItems.Add(hex);
            item.SubItems.Add(ascii);

            // Highlight the row that holds the base address.
            long baseEnd = _hexStart + (long)e.ItemIndex * HexRowSize + len - 1;
            long rowStart = _hexStart + (long)e.ItemIndex * HexRowSize;
            if (_hexBase >= rowStart && _hexBase <= baseEnd)
            {
                item.BackColor = Color.LightSteelBlue;
                item.Font = new Font(_lvHex.Font, FontStyle.Bold);
            }
            e.Item = item;
        }

        /// <summary>Converts bytes to a printable ASCII string (non-printable = '.').</summary>
        private static string ToPrintableAscii(byte[] data, int offset, int length)
        {
            char[] chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                byte b = data[offset + i];
                chars[i] = b >= 0x20 && b < 0x7f ? (char)b : '.';
            }
            return new string(chars);
        }

        /// <summary>Re-reads the cached block and redraws only the on-screen rows.</summary>
        private void RefreshHexValues()
        {
            if (_hexBase < 0 || !_mem.IsAttached) return;
            if (_lvHex.VirtualListSize == 0) return;
            if (_tabs.SelectedTab != _tabHex) return;   // not visible; skip the reads

            int bytes = _hexRows * HexRowSize;
            int read = _mem.Read(_hexStart, _hexBuf, bytes);
            if (read < bytes) Array.Resize(ref _hexBuf, Math.Max(0, read));

            try
            {
                int top = _lvHex.TopItem != null ? _lvHex.TopItem.Index : 0;
                int rowHeight = _lvHex.TopItem != null && _lvHex.TopItem.Bounds.Height > 0
                                    ? _lvHex.TopItem.Bounds.Height : 18;
                int perPage = Math.Max(1, _lvHex.ClientSize.Height / rowHeight);
                int last = Math.Min(_lvHex.VirtualListSize - 1, top + perPage + 1);
                if (last >= top) _lvHex.RedrawItems(top, last, true);
            }
            catch (ArgumentOutOfRangeException)
            {
                // list shrank under us between the bounds check and the redraw
            }
        }

        // =================================================================
        // Saved / frozen table
        // =================================================================

        private FrozenEntry FindFrozen(long address)
        {
            for (int i = 0; i < _frozen.Count; i++)
                if (_frozen[i].Address == address) return _frozen[i];
            return null;
        }

        /// <summary>Set while the table is being repopulated, so ItemChecked ignores its own edits.</summary>
        private bool _suppressFrozenEvents;

        private void RebuildFrozenList()
        {
            _suppressFrozenEvents = true;
            _lvFrozen.BeginUpdate();
            try
            {
                _lvFrozen.Items.Clear();
                for (int i = 0; i < _frozen.Count; i++)
                {
                    FrozenEntry f = _frozen[i];

                    ListViewItem item = new ListViewItem("");
                    item.Checked = f.Frozen;
                    item.SubItems.Add(FormatAddress(f.Address));
                    item.SubItems.Add(TypeName(f.Type));
                    item.SubItems.Add(f.Text);
                    item.SubItems.Add(ReadCurrent(f));
                    _lvFrozen.Items.Add(item);
                }
            }
            finally
            {
                _lvFrozen.EndUpdate();
                _suppressFrozenEvents = false;
            }

            _btnRemoveFrozen.Enabled = _frozen.Count > 0;
            _btnClearFrozen.Enabled = _frozen.Count > 0;
        }

        private string ReadCurrent(FrozenEntry f)
        {
            int size = ScanEngine.SizeOf(f.Type);
            if (_mem.IsAttached && _mem.TryReadValue(f.Address, _cellBuf, size))
                return ScanEngine.Format(f.Type, _cellBuf, 0);
            return "??";
        }

        /// <summary>Updates just the Current column in place, so the table does not flicker.</summary>
        private void RefreshFrozenValues()
        {
            if (_frozen.Count == 0 || !_mem.IsAttached) return;
            if (_lvFrozen.Items.Count != _frozen.Count) return;

            for (int i = 0; i < _frozen.Count; i++)
            {
                string current = ReadCurrent(_frozen[i]);
                ListViewItem item = _lvFrozen.Items[i];
                if (item.SubItems[4].Text != current) item.SubItems[4].Text = current;
            }
        }

        private void OnFrozenClick(object sender, MouseEventArgs e)
        {
            ListViewHitTestInfo hit = _lvFrozen.HitTest(e.Location);
            if (hit.Item == null) return;

            int index = hit.Item.Index;
            if (index < 0 || index >= _frozen.Count) return;

            if (e.Button == MouseButtons.Right)
            {
                ShowNearby(_frozen[index].Address, _frozen[index].Type);
                return;
            }

            if (e.Button != MouseButtons.Left) return;

            // Column 0 is the freeze checkbox; let ItemChecked handle that click.
            if (e.X < _lvFrozen.Columns[0].Width) return;

            EditFrozen(index);
        }

        private void OnFrozenKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete)
            {
                RemoveSelectedFrozen();
            }
            else if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                if (_lvFrozen.SelectedIndices.Count > 0)
                    EditFrozen(_lvFrozen.SelectedIndices[0]);
            }
        }

        /// <summary>Click on a saved entry: prompt for a new value and write it.</summary>
        private void EditFrozen(int index)
        {
            if (index < 0 || index >= _frozen.Count) return;
            if (!EnsureAttached()) return;

            FrozenEntry entry = _frozen[index];

            using (ValueDialog dlg = new ValueDialog(_mem, entry.Address, entry.Type,
                                                     entry.Text, entry.Frozen))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                ApplyValue(entry.Address, entry.Type, dlg.Data, dlg.Text2, dlg.Freeze);
            }
        }

        private void OnFrozenItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (_suppressFrozenEvents) return;

            int index = e.Item.Index;
            if (index < 0 || index >= _frozen.Count) return;

            _frozen[index].Frozen = e.Item.Checked;

            // Re-assert immediately so ticking the box takes effect without waiting a tick.
            if (e.Item.Checked && _mem.IsAttached)
                _mem.Write(_frozen[index].Address, _frozen[index].Data);

            AutoSaveAddresses();
        }

        private void RemoveSelectedFrozen()
        {
            if (_lvFrozen.SelectedIndices.Count == 0) return;
            int index = _lvFrozen.SelectedIndices[0];
            if (index < 0 || index >= _frozen.Count) return;

            _frozen.RemoveAt(index);
            RebuildFrozenList();
            _lvResults.Invalidate();
            AutoSaveAddresses();
        }

        // =================================================================
        // Save / load addresses to disk
        // =================================================================

        /// <summary>
        /// Converts the in-memory frozen table into serializable entries tagged
        /// with the attached process name. Returns null when not attached.
        /// </summary>
        private List<SavedEntry> ToSavedEntries()
        {
            if (!_mem.IsAttached) return null;
            List<SavedEntry> entries = new List<SavedEntry>();
            for (int i = 0; i < _frozen.Count; i++)
            {
                FrozenEntry f = _frozen[i];
                SavedEntry e = new SavedEntry();
                e.Address = f.Address;
                e.Type = (int)f.Type;
                e.Text = f.Text;
                e.DataHex = SaveData.BytesToHex(f.Data);
                e.Frozen = f.Frozen;
                entries.Add(e);
            }
            return entries;
        }

        /// <summary>
        /// Writes the current frozen table to the per-process save file. Called
        /// after every mutation so the on-disk state always matches the table.
        /// </summary>
        private void AutoSaveAddresses()
        {
            if (!_mem.IsAttached) return;
            List<SavedEntry> entries = ToSavedEntries();
            if (entries != null) SaveData.Save(_mem.ProcessName, entries);
        }

        private void OnSaveAddresses(object sender, EventArgs e)
        {
            if (!_mem.IsAttached)
            {
                MessageBox.Show(this, "Attach to a process first.", "Save addresses",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<SavedEntry> entries = ToSavedEntries();
            if (entries == null) return;

            // Keep the silent auto-save so the default file stays current, then
            // let the user pick a folder and file name for an explicit export.
            SaveData.Save(_mem.ProcessName, entries);

            using (SaveFileDialog dlg = new SaveFileDialog())
            {
                dlg.Filter = "XML address files (*.xml)|*.xml|All files (*.*)|*.*";
                dlg.FilterIndex = 1;
                dlg.DefaultExt = "xml";
                dlg.AddExtension = true;
                dlg.FileName = SaveData.DefaultFileName(_mem.ProcessName);
                dlg.InitialDirectory = SaveData.SaveDirectory;
                dlg.Title = "Save addresses";
                dlg.OverwritePrompt = true;

                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                SaveData.SaveToFile(dlg.FileName, entries);
            }

            MessageBox.Show(this, "Saved " + entries.Count + " address(es) for " +
                                  _mem.ProcessName + ".",
                            "Save addresses", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnLoadAddresses(object sender, EventArgs e)
        {
            if (!_mem.IsAttached)
            {
                MessageBox.Show(this, "Attach to a process first.", "Load addresses",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string initial = SaveData.SaveDirectory;
            string suggested = Path.Combine(initial, SaveData.DefaultFileName(_mem.ProcessName));

            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "XML address files (*.xml)|*.xml|All files (*.*)|*.*";
                dlg.FilterIndex = 1;
                dlg.DefaultExt = "xml";
                dlg.InitialDirectory = initial;
                dlg.FileName = suggested;
                dlg.Title = "Load addresses";
                dlg.CheckFileExists = true;

                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                List<SavedEntry> entries = SaveData.LoadFromFile(dlg.FileName);
                if (entries.Count == 0)
                {
                    MessageBox.Show(this, "No saved addresses found in:\r\n" + dlg.FileName,
                                    "Load addresses", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                MergeLoadedEntries(entries, dlg.FileName);
                return;
            }
        }

        /// <summary>
        /// Merges a loaded entry set into the frozen table by address: keeps any
        /// live entry, adds anything saved but not present. Shared by the dialog
        /// load path and the original auto-load path. <paramref name="sourcePath"/>
        /// is only used for the status message; pass null to mention the process
        /// name instead.
        /// </summary>
        private void MergeLoadedEntries(List<SavedEntry> entries, string sourcePath)
        {
            // Merge by address: keep any live entry, fill in anything saved but
            // not currently present. A saved entry whose address is already in
            // the table is left alone -- the live value is newer.
            int added = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                SavedEntry se = entries[i];
                if (se.Type < 0 || se.Type > 2) continue;   // unknown ScanType; skip
                if (FindFrozen(se.Address) != null) continue;

                FrozenEntry fe = new FrozenEntry();
                fe.Address = se.Address;
                fe.Type = (ScanType)se.Type;
                fe.Text = se.Text != null ? se.Text : "";
                byte[] data = SaveData.HexToBytes(se.DataHex);
                fe.Data = data != null && data.Length > 0 ? data : new byte[ScanEngine.SizeOf(fe.Type)];
                fe.Frozen = false;   // never auto-freeze on load; let the user arm it
                _frozen.Add(fe);
                added++;
            }

            RebuildFrozenList();
            _lvResults.Invalidate();

            string where = sourcePath != null ? ("from:\r\n" + sourcePath)
                                              : ("for " + _mem.ProcessName + ".");
            string msg = "Loaded " + added + " of " + entries.Count +
                         " address(es) " + where;
            if (added != entries.Count)
                msg += "\r\n" + (entries.Count - added) + " were already present.";
            MessageBox.Show(this, msg, "Load addresses",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>
        /// Restores any saved addresses for a freshly-attached process. Called
        /// from OnAttach after a successful attach. Silent when there is nothing
        /// to restore -- attaching is not the moment for a dialog box.
        /// </summary>
        private void AutoLoadAddresses()
        {
            if (!_mem.IsAttached) return;

            List<SavedEntry> entries = SaveData.Load(_mem.ProcessName);
            if (entries.Count == 0) return;

            for (int i = 0; i < entries.Count; i++)
            {
                SavedEntry se = entries[i];
                if (se.Type < 0 || se.Type > 2) continue;
                if (FindFrozen(se.Address) != null) continue;

                FrozenEntry fe = new FrozenEntry();
                fe.Address = se.Address;
                fe.Type = (ScanType)se.Type;
                fe.Text = se.Text != null ? se.Text : "";
                byte[] data = SaveData.HexToBytes(se.DataHex);
                fe.Data = data != null && data.Length > 0 ? data : new byte[ScanEngine.SizeOf(fe.Type)];
                fe.Frozen = false;
                _frozen.Add(fe);
            }

            RebuildFrozenList();
            _lvResults.Invalidate();
        }

        private void OnFreezeTick(object sender, EventArgs e)
        {
            if (_frozen.Count == 0 || !_mem.IsAttached) return;
            for (int i = 0; i < _frozen.Count; i++)
                if (_frozen[i].Frozen)
                    _mem.Write(_frozen[i].Address, _frozen[i].Data);
        }

        // =================================================================

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _refreshTimer.Stop();
            _freezeTimer.Stop();
            if (_engine != null) _engine.Cancel = true;

            // Last chance to persist anything changed since the last auto-save.
            AutoSaveAddresses();

            Thread worker = _worker;
            if (worker != null && worker.IsAlive) worker.Join(2000);

            _mem.Dispose();
            base.OnFormClosing(e);
        }
    }
}
