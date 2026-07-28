using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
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
        private ListView _lvResults;

        // -- saved / frozen table --
        private ListView _lvFrozen;
        private Button   _btnRemoveFrozen, _btnClearFrozen;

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

            // ---------------- results ----------------
            Label lblResults = new Label();
            lblResults.Text = "Scan results  -  click a row to set its value";
            lblResults.Location = new Point(12, 240);
            lblResults.Size = new Size(400, 18);
            lblResults.ForeColor = Color.DimGray;
            Controls.Add(lblResults);

            _lvResults = new ListView();
            _lvResults.Location = new Point(10, 260);
            _lvResults.Size = new Size(860, 190);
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
            Controls.Add(_lvResults);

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

            _btnRemoveFrozen = new Button();
            _btnRemoveFrozen.Text = "Remove";
            _btnRemoveFrozen.Location = new Point(10, 128);
            _btnRemoveFrozen.Size = new Size(96, 26);
            _btnRemoveFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRemoveFrozen.Click += delegate { RemoveSelectedFrozen(); };
            grpFrozen.Controls.Add(_btnRemoveFrozen);

            _btnClearFrozen = new Button();
            _btnClearFrozen.Text = "Clear all";
            _btnClearFrozen.Location = new Point(112, 128);
            _btnClearFrozen.Size = new Size(96, 26);
            _btnClearFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnClearFrozen.Click += delegate { _frozen.Clear(); RebuildFrozenList(); };
            grpFrozen.Controls.Add(_btnClearFrozen);

            Label hint = new Label();
            hint.Text = "Tick Freeze to keep re-writing a value the game tries to reset.";
            hint.Location = new Point(216, 133);
            hint.Size = new Size(500, 18);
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
                _lblStatus.Text = string.Format("Attached to {0} (pid {1}), {2}{3}.",
                                                _mem.ProcessName, _mem.Pid,
                                                _mem.Is32Bit ? "32-bit" : "64-bit",
                                                entry.IsService ? " service process" : " process");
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
            byte[] target;
            if (!ScanEngine.TryParse(type, _txtValue.Text, out target))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(type) + " value to scan for.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtValue.Focus();
                return;
            }

            bool aligned = _chkAligned.Checked;
            bool mapped = _chkMapped.Checked;
            _resultType = type;

            StartScan(delegate
            {
                return _engine.FirstScan(type, target, aligned, mapped);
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
            byte[] target = null;
            if (filter == ScanFilter.Exact &&
                !ScanEngine.TryParse(_resultType, _txtValue.Text, out target))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(_resultType) +
                                      " value, or pick a filter such as Increased.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtValue.Focus();
                return;
            }

            ScanResults prev = _results;
            ScanType type = _resultType;

            StartScan(delegate
            {
                return _engine.NextScan(prev, type, filter, target);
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

            // Relative filters do not need a typed value.
            bool needsValue = !_hasFirstScan || SelectedFilter == ScanFilter.Exact;
            _txtValue.Enabled = idle && needsValue;

            _lvFrozen.Enabled = attached;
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
            if (e.Button != MouseButtons.Left) return;
            ListViewHitTestInfo hit = _lvResults.HitTest(e.Location);
            if (hit.Item == null) return;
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
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (_scanning || !_mem.IsAttached) return;

            if (_results != null && _lvResults.VirtualListSize > 0)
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

            // Runs even with no scan results: saved addresses outlive a New Scan.
            RefreshFrozenValues();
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
            if (e.Button != MouseButtons.Left) return;

            ListViewHitTestInfo hit = _lvFrozen.HitTest(e.Location);
            if (hit.Item == null) return;

            // Column 0 is the freeze checkbox; let ItemChecked handle that click.
            if (e.X < _lvFrozen.Columns[0].Width) return;

            EditFrozen(hit.Item.Index);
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
        }

        private void RemoveSelectedFrozen()
        {
            if (_lvFrozen.SelectedIndices.Count == 0) return;
            int index = _lvFrozen.SelectedIndices[0];
            if (index < 0 || index >= _frozen.Count) return;

            _frozen.RemoveAt(index);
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

            Thread worker = _worker;
            if (worker != null && worker.IsAlive) worker.Join(2000);

            _mem.Dispose();
            base.OnFormClosing(e);
        }
    }
}
