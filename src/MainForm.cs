using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace GameMaster
{
    internal sealed class FrozenEntry
    {
        public long     Address;
        public ScanType Type;
        public byte[]   Data;
        public string   Text;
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
        private long _selectedAddress = -1;

        // -- process bar --
        private ComboBox _cboProcess;
        private Button   _btnRefresh, _btnAttach;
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

        // -- edit panel --
        private TextBox  _txtAddress, _txtCurrent, _txtNewValue;
        private Button   _btnWrite;
        private CheckBox _chkFreeze;

        // -- frozen --
        private ListBox _lstFrozen;
        private Button  _btnRemoveFrozen;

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
            grpProc.Size = new Size(860, 78);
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

            _lblStatus = new Label();
            _lblStatus.Text = "Not attached.";
            _lblStatus.Location = new Point(14, 54);
            _lblStatus.Size = new Size(740, 18);
            _lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _lblStatus.ForeColor = Color.DimGray;
            grpProc.Controls.Add(_lblStatus);

            // ---------------- scan bar ----------------
            GroupBox grpScan = new GroupBox();
            grpScan.Text = "Scan";
            grpScan.Location = new Point(10, 92);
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
            _lvResults = new ListView();
            _lvResults.Location = new Point(10, 216);
            _lvResults.Size = new Size(560, 300);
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
            _lvResults.ItemActivate += OnResultActivate;
            _lvResults.Columns.Add("Address", 150, HorizontalAlignment.Left);
            _lvResults.Columns.Add("Value", 130, HorizontalAlignment.Left);
            _lvResults.Columns.Add("Previous", 130, HorizontalAlignment.Left);
            Controls.Add(_lvResults);

            // ---------------- frozen list ----------------
            GroupBox grpFrozen = new GroupBox();
            grpFrozen.Text = "Frozen addresses";
            grpFrozen.Location = new Point(578, 216);
            grpFrozen.Size = new Size(292, 300);
            grpFrozen.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Right;
            Controls.Add(grpFrozen);

            _lstFrozen = new ListBox();
            _lstFrozen.Location = new Point(10, 22);
            _lstFrozen.Size = new Size(272, 236);
            _lstFrozen.Anchor = AnchorStyles.Top | AnchorStyles.Bottom |
                                AnchorStyles.Left | AnchorStyles.Right;
            _lstFrozen.KeyDown += OnFrozenKeyDown;
            grpFrozen.Controls.Add(_lstFrozen);

            _btnRemoveFrozen = new Button();
            _btnRemoveFrozen.Text = "Remove selected";
            _btnRemoveFrozen.Location = new Point(10, 264);
            _btnRemoveFrozen.Size = new Size(140, 26);
            _btnRemoveFrozen.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            _btnRemoveFrozen.Click += delegate { RemoveSelectedFrozen(); };
            grpFrozen.Controls.Add(_btnRemoveFrozen);

            // ---------------- edit panel ----------------
            GroupBox grpEdit = new GroupBox();
            grpEdit.Text = "Selected address  (double-click a result)";
            grpEdit.Location = new Point(10, 524);
            grpEdit.Size = new Size(860, 96);
            grpEdit.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(grpEdit);

            Label lblAddr = new Label();
            lblAddr.Text = "Address:";
            lblAddr.Location = new Point(12, 30);
            lblAddr.Size = new Size(58, 18);
            grpEdit.Controls.Add(lblAddr);

            _txtAddress = new TextBox();
            _txtAddress.Location = new Point(72, 27);
            _txtAddress.Size = new Size(150, 24);
            _txtAddress.ReadOnly = true;
            _txtAddress.BackColor = SystemColors.Control;
            grpEdit.Controls.Add(_txtAddress);

            Label lblCur = new Label();
            lblCur.Text = "Current:";
            lblCur.Location = new Point(238, 30);
            lblCur.Size = new Size(54, 18);
            grpEdit.Controls.Add(lblCur);

            _txtCurrent = new TextBox();
            _txtCurrent.Location = new Point(294, 27);
            _txtCurrent.Size = new Size(120, 24);
            _txtCurrent.ReadOnly = true;
            _txtCurrent.BackColor = SystemColors.Control;
            grpEdit.Controls.Add(_txtCurrent);

            Label lblNew = new Label();
            lblNew.Text = "New value:";
            lblNew.Location = new Point(430, 30);
            lblNew.Size = new Size(70, 18);
            grpEdit.Controls.Add(lblNew);

            _txtNewValue = new TextBox();
            _txtNewValue.Location = new Point(502, 27);
            _txtNewValue.Size = new Size(120, 24);
            _txtNewValue.KeyDown += OnNewValueKeyDown;
            grpEdit.Controls.Add(_txtNewValue);

            _btnWrite = new Button();
            _btnWrite.Text = "Write";
            _btnWrite.Location = new Point(634, 26);
            _btnWrite.Size = new Size(80, 26);
            _btnWrite.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnWrite.Click += OnWrite;
            grpEdit.Controls.Add(_btnWrite);

            _chkFreeze = new CheckBox();
            _chkFreeze.Text = "Freeze";
            _chkFreeze.Location = new Point(724, 29);
            _chkFreeze.Size = new Size(80, 22);
            _chkFreeze.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _chkFreeze.CheckedChanged += OnFreezeChanged;
            grpEdit.Controls.Add(_chkFreeze);

            Label hint = new Label();
            hint.Text = "Scan for a value, change it in the game, then Next Scan again until one address remains.";
            hint.Location = new Point(12, 60);
            hint.Size = new Size(700, 18);
            hint.ForeColor = Color.DimGray;
            grpEdit.Controls.Add(hint);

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

        private void RefreshProcessList()
        {
            _cboProcess.BeginUpdate();
            try
            {
                _cboProcess.Items.Clear();
                Process[] all = Process.GetProcesses();
                List<string> names = new List<string>();
                for (int i = 0; i < all.Length; i++)
                {
                    try
                    {
                        names.Add(string.Format("{0}  (pid {1})", all[i].ProcessName, all[i].Id));
                    }
                    catch
                    {
                        // process died between enumeration and access -- skip it
                    }
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                _cboProcess.Items.AddRange(names.ToArray());
                if (_cboProcess.Items.Count > 0) _cboProcess.SelectedIndex = 0;
            }
            finally
            {
                _cboProcess.EndUpdate();
            }
        }

        private static int ParsePidFromEntry(string entry)
        {
            if (string.IsNullOrEmpty(entry)) return -1;
            int open = entry.LastIndexOf("(pid ", StringComparison.Ordinal);
            int close = entry.LastIndexOf(')');
            if (open < 0 || close <= open) return -1;
            string digits = entry.Substring(open + 5, close - open - 5).Trim();
            int pid;
            return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)
                       ? pid : -1;
        }

        private void OnAttach(object sender, EventArgs e)
        {
            if (_scanning) return;

            int pid = ParsePidFromEntry(_cboProcess.SelectedItem as string);
            if (pid < 0)
            {
                MessageBox.Show(this, "Select a process first.", "Game Master",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                _mem.Attach(pid);
                ResetScan();
                _lblStatus.Text = string.Format("Attached to {0} (pid {1}), {2} process.",
                                                _mem.ProcessName, _mem.Pid,
                                                _mem.Is32Bit ? "32-bit" : "64-bit");
                _lblStatus.ForeColor = Color.DarkGreen;
            }
            catch (Exception ex)
            {
                _mem.Detach();
                _lblStatus.Text = "Not attached.";
                _lblStatus.ForeColor = Color.Firebrick;
                MessageBox.Show(this, ex.Message, "Attach failed",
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
            _selectedAddress = -1;
            _txtAddress.Text = "";
            _txtCurrent.Text = "";
            _chkFreeze.Checked = false;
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

            bool haveSelection = _selectedAddress >= 0 && attached;
            _btnWrite.Enabled = haveSelection;
            _txtNewValue.Enabled = haveSelection;
            _chkFreeze.Enabled = haveSelection;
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
            if (address == _selectedAddress) item.BackColor = Color.LightGoldenrodYellow;
            e.Item = item;
        }

        private static string FormatAddress(long address)
        {
            return address.ToString("X").PadLeft(8, '0');
        }

        private void OnResultActivate(object sender, EventArgs e)
        {
            if (_results == null) return;
            if (_lvResults.SelectedIndices.Count == 0) return;

            int index = _lvResults.SelectedIndices[0];
            if (index < 0 || index >= _results.Count) return;

            _selectedAddress = _results.Addresses[index];
            _txtAddress.Text = FormatAddress(_selectedAddress);

            int size = _results.ValueSize;
            string current = _mem.TryReadValue(_selectedAddress, _cellBuf, size)
                                 ? ScanEngine.Format(_resultType, _cellBuf, 0)
                                 : "??";
            _txtCurrent.Text = current;
            if (_txtNewValue.Text.Length == 0) _txtNewValue.Text = current;

            _chkFreeze.CheckedChanged -= OnFreezeChanged;
            _chkFreeze.Checked = FindFrozen(_selectedAddress) != null;
            _chkFreeze.CheckedChanged += OnFreezeChanged;

            UpdateControlState();
            _txtNewValue.Focus();
            _txtNewValue.SelectAll();
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (_scanning || _results == null || !_mem.IsAttached) return;
            if (_lvResults.VirtualListSize == 0) return;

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

            if (_selectedAddress >= 0 && _results != null)
            {
                if (_mem.TryReadValue(_selectedAddress, _cellBuf, _results.ValueSize))
                    _txtCurrent.Text = ScanEngine.Format(_resultType, _cellBuf, 0);
            }
        }

        // =================================================================
        // Write and freeze
        // =================================================================

        private void OnNewValueKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            OnWrite(sender, EventArgs.Empty);
        }

        private void OnWrite(object sender, EventArgs e)
        {
            if (_selectedAddress < 0) return;
            if (!EnsureAttached()) return;

            byte[] data;
            if (!ScanEngine.TryParse(_resultType, _txtNewValue.Text, out data))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(_resultType) + " value to write.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtNewValue.Focus();
                return;
            }

            if (!_mem.Write(_selectedAddress, data))
            {
                MessageBox.Show(this, "Write failed at " + FormatAddress(_selectedAddress) +
                                      ". The page may be protected or no longer mapped.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Keep a frozen entry in sync with what was just written.
            FrozenEntry existing = FindFrozen(_selectedAddress);
            if (existing != null)
            {
                existing.Data = data;
                existing.Text = _txtNewValue.Text.Trim();
                RebuildFrozenList();
            }

            if (_mem.TryReadValue(_selectedAddress, _cellBuf, _resultTypeSize()))
                _txtCurrent.Text = ScanEngine.Format(_resultType, _cellBuf, 0);
            _lvResults.Invalidate();
        }

        private int _resultTypeSize()
        {
            return _results != null ? _results.ValueSize : ScanEngine.SizeOf(_resultType);
        }

        private void OnFreezeChanged(object sender, EventArgs e)
        {
            if (_selectedAddress < 0) return;

            if (_chkFreeze.Checked)
            {
                byte[] data;
                if (!ScanEngine.TryParse(_resultType, _txtNewValue.Text, out data))
                {
                    MessageBox.Show(this, "Enter a valid value before freezing.", "Game Master",
                                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                    _chkFreeze.CheckedChanged -= OnFreezeChanged;
                    _chkFreeze.Checked = false;
                    _chkFreeze.CheckedChanged += OnFreezeChanged;
                    return;
                }

                FrozenEntry entry = FindFrozen(_selectedAddress);
                if (entry == null)
                {
                    entry = new FrozenEntry();
                    entry.Address = _selectedAddress;
                    _frozen.Add(entry);
                }
                entry.Type = _resultType;
                entry.Data = data;
                entry.Text = _txtNewValue.Text.Trim();
            }
            else
            {
                FrozenEntry entry = FindFrozen(_selectedAddress);
                if (entry != null) _frozen.Remove(entry);
            }
            RebuildFrozenList();
        }

        private FrozenEntry FindFrozen(long address)
        {
            for (int i = 0; i < _frozen.Count; i++)
                if (_frozen[i].Address == address) return _frozen[i];
            return null;
        }

        private void RebuildFrozenList()
        {
            _lstFrozen.BeginUpdate();
            try
            {
                _lstFrozen.Items.Clear();
                for (int i = 0; i < _frozen.Count; i++)
                {
                    FrozenEntry f = _frozen[i];
                    _lstFrozen.Items.Add(string.Format("{0} = {1}  ({2})",
                                                       FormatAddress(f.Address), f.Text,
                                                       TypeName(f.Type)));
                }
            }
            finally
            {
                _lstFrozen.EndUpdate();
            }
        }

        private void OnFrozenKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) RemoveSelectedFrozen();
        }

        private void RemoveSelectedFrozen()
        {
            int index = _lstFrozen.SelectedIndex;
            if (index < 0 || index >= _frozen.Count) return;

            long address = _frozen[index].Address;
            _frozen.RemoveAt(index);
            RebuildFrozenList();

            if (address == _selectedAddress)
            {
                _chkFreeze.CheckedChanged -= OnFreezeChanged;
                _chkFreeze.Checked = false;
                _chkFreeze.CheckedChanged += OnFreezeChanged;
            }
        }

        private void OnFreezeTick(object sender, EventArgs e)
        {
            if (_frozen.Count == 0 || !_mem.IsAttached) return;
            for (int i = 0; i < _frozen.Count; i++)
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
