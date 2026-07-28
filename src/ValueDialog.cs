using System;
using System.Drawing;
using System.Windows.Forms;

namespace GameMaster
{
    /// <summary>
    /// Modal editor for a single address. Opened by clicking a scan result or a saved
    /// entry; on OK the caller writes <see cref="Data"/> and moves the address into the
    /// frozen table. Shows the target's live value while open so you can see what you
    /// are about to overwrite.
    /// </summary>
    internal sealed class ValueDialog : Form
    {
        private readonly ProcessMemory _mem;
        private readonly long          _address;
        private readonly ScanType      _type;
        private readonly int           _size;
        private readonly byte[]        _buf = new byte[8];

        private Label    _lblCurrent;
        private TextBox  _txtValue;
        private CheckBox _chkFreeze;
        private System.Windows.Forms.Timer _timer;

        /// <summary>Parsed bytes to write. Valid only when the dialog returned OK.</summary>
        public byte[] Data { get; private set; }

        /// <summary>The value as typed, for display in the frozen table.</summary>
        public string Text2 { get; private set; }

        /// <summary>Whether the address should be re-written continuously.</summary>
        public bool Freeze { get; private set; }

        public ValueDialog(ProcessMemory mem, long address, ScanType type,
                           string initialValue, bool freeze)
        {
            _mem = mem;
            _address = address;
            _type = type;
            _size = ScanEngine.SizeOf(type);

            BuildUi(address, type, initialValue, freeze);
        }

        private void BuildUi(long address, ScanType type, string initialValue, bool freeze)
        {
            Text = "Set value";
            ClientSize = new Size(384, 194);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            Font = new Font("Segoe UI", 9f);

            Font mono = new Font(FontFamily.GenericMonospace, 9.5f, FontStyle.Bold);

            AddLabel("Address:", 16, 18);
            Label addr = AddLabel(address.ToString("X").PadLeft(8, '0'), 92, 18);
            addr.Font = mono;
            addr.AutoSize = true;

            AddLabel("Type:", 16, 44);
            AddLabel(TypeName(type), 92, 44);

            AddLabel("Current:", 16, 70);
            _lblCurrent = AddLabel("--", 92, 70);
            _lblCurrent.Font = mono;
            _lblCurrent.AutoSize = true;

            AddLabel("New value:", 16, 100);
            _txtValue = new TextBox();
            _txtValue.Location = new Point(92, 97);
            _txtValue.Size = new Size(150, 24);
            _txtValue.Text = initialValue != null ? initialValue : "";
            Controls.Add(_txtValue);

            _chkFreeze = new CheckBox();
            _chkFreeze.Text = "Freeze (keep re-writing this value)";
            _chkFreeze.Location = new Point(92, 126);
            _chkFreeze.Size = new Size(260, 22);
            _chkFreeze.Checked = freeze;
            Controls.Add(_chkFreeze);

            Button ok = new Button();
            ok.Text = "OK";
            ok.Location = new Point(196, 158);
            ok.Size = new Size(84, 26);
            ok.Click += OnOk;
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.Location = new Point(288, 158);
            cancel.Size = new Size(84, 26);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;

            // Live view of the target value while the dialog is open.
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 250;
            _timer.Tick += delegate { RefreshCurrent(); };
            _timer.Start();
            RefreshCurrent();
        }

        private Label AddLabel(string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(text.Length > 12 ? 260 : 76, 18);
            Controls.Add(l);
            return l;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _txtValue.Focus();
            _txtValue.SelectAll();
        }

        private void RefreshCurrent()
        {
            if (_mem != null && _mem.IsAttached && _mem.TryReadValue(_address, _buf, _size))
                _lblCurrent.Text = ScanEngine.Format(_type, _buf, 0);
            else
                _lblCurrent.Text = "unreadable";
        }

        private void OnOk(object sender, EventArgs e)
        {
            byte[] parsed;
            if (!ScanEngine.TryParse(_type, _txtValue.Text, out parsed))
            {
                MessageBox.Show(this, "Enter a valid " + TypeName(_type) + " value.",
                                "Game Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtValue.Focus();
                _txtValue.SelectAll();
                return;   // keep the dialog open
            }

            Data = parsed;
            Text2 = _txtValue.Text.Trim();
            Freeze = _chkFreeze.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            base.OnFormClosed(e);
        }

        private static string TypeName(ScanType t)
        {
            switch (t)
            {
                case ScanType.Float: return "float";
                case ScanType.Int64: return "8 bytes (Int64)";
                default: return "4 bytes (Int32)";
            }
        }
    }
}
