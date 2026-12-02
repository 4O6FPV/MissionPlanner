#if !LIB
using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using MissionPlanner.Utilities;

namespace MissionPlanner.Controls
{
    /// <summary>
    /// The NTRIP window, opened from the NTRIP button in the menu bar: the state of the link, the saved
    /// presets, and the caster login for the preset in use.
    /// </summary>
    public sealed class NtripForm : Form
    {
        private const int ContentWidth = 440;

        private static NtripForm shown;

        private readonly NtripPresetStore store;
        private NtripPreset editing;
        private bool loading;
        private bool editable = true;
        private Point anchor;
        private bool anchored;

        private readonly Light light = new Light { Margin = new Padding(0, 2, 6, 0) };
        private readonly Label headline = new Label { AutoSize = true, Margin = new Padding(0, 2, 0, 0) };

        // room for three lines, so the window keeps its size as messages come and go
        private readonly Label detail = new Label { AutoSize = false, Size = new Size(ContentWidth, 44), Margin = new Padding(0, 4, 0, 0) };
        private readonly Label vehicle = new Label { AutoSize = true, Margin = new Padding(0, 2, 0, 10) };

        private readonly ComboBox presets = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        private readonly MyButton add = new MyButton { Text = "New", Size = new Size(52, 23), Margin = new Padding(3, 0, 0, 0) };
        private readonly MyButton copy = new MyButton { Text = "Copy", Size = new Size(52, 23), Margin = new Padding(3, 0, 0, 0) };
        private readonly MyButton rename = new MyButton { Text = "Rename", Size = new Size(62, 23), Margin = new Padding(3, 0, 0, 0) };
        private readonly MyButton delete = new MyButton { Text = "Delete", Size = new Size(56, 23), Margin = new Padding(3, 0, 0, 0) };

        private readonly TextBox host = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right };
        private readonly TextBox port = new TextBox { Width = 70, MaxLength = 5 };
        private readonly TextBox mount = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right };
        private readonly MyButton search = new MyButton { Text = "Search", Size = new Size(70, 23), Margin = new Padding(3, 0, 0, 0) };
        private readonly TextBox user = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right };
        private readonly TextBox password = new TextBox { UseSystemPasswordChar = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        private readonly CheckBox showPassword = new CheckBox { Text = "Show", AutoSize = true, Margin = new Padding(6, 3, 0, 0) };
        private readonly CheckBox connectOnStart = new CheckBox { Text = "Connect on start", AutoSize = true };
        private readonly CheckBox ntripV1 = new CheckBox { Text = "Use NTRIP version 1", AutoSize = true };

        private readonly MyButton connect = new MyButton { Text = "Connect", Size = new Size(100, 26) };
        private readonly MyButton close = new MyButton { Text = "Close", Size = new Size(80, 26), Margin = new Padding(6, 3, 0, 3) };

        private readonly ToolTip tips = new ToolTip();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

        /// <summary>Opens the window under a menu bar item, or brings it forward when it is already open.</summary>
        public static void ShowWindow(ToolStripItem under)
        {
            if (shown != null && !shown.IsDisposed)
            {
                if (shown.WindowState == FormWindowState.Minimized)
                    shown.WindowState = FormWindowState.Normal;
                shown.Activate();
                return;
            }

            shown = new NtripForm();

            try
            {
                if (under != null && under.Owner != null)
                {
                    shown.anchor = under.Owner.PointToScreen(new Point(under.Bounds.Right, under.Bounds.Bottom));
                    shown.anchored = true;
                }
            }
            catch
            {
                // without the button's place the window opens in the middle of the screen
            }

            if (MainV2.instance != null && !MainV2.instance.IsDisposed)
                shown.Show(MainV2.instance);
            else
                shown.Show();
        }

        public NtripForm()
        {
            store = NtripPresetStore.Load();

            Text = "NTRIP";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            headline.Font = new Font(Font, FontStyle.Bold);

            var grid = new TableLayoutPanel
            {
                ColumnCount = 3,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                MinimumSize = new Size(ContentWidth, 0),
                Margin = new Padding(0)
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var state = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            state.Controls.Add(light);
            state.Controls.Add(headline);
            Span(grid, state);
            Span(grid, detail);
            Span(grid, vehicle);

            var presetButtons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 3, 0, 3) };
            presetButtons.Controls.AddRange(new Control[] { add, copy, rename, delete });
            Row(grid, "Preset", presets, presetButtons);

            Row(grid, "Address", host, null);
            Row(grid, "Port", port, null);
            Row(grid, "Mount point", mount, search);
            Row(grid, "Username or email", user, null);
            Row(grid, "Password", password, showPassword);
            Row(grid, "", connectOnStart, null);
            Row(grid, "", ntripV1, null);

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Anchor = AnchorStyles.Right,
                Margin = new Padding(0, 10, 0, 0)
            };
            buttons.Controls.Add(close);
            buttons.Controls.Add(connect);
            Span(grid, buttons);

            Controls.Add(grid);

            tips.SetToolTip(host, "The caster's address, for example rtk2go.com");
            tips.SetToolTip(port, "Usually 2101");
            tips.SetToolTip(mount, "The base station or network stream to use");
            tips.SetToolTip(search, "List the mount points this caster offers");
            tips.SetToolTip(connectOnStart, "Connect with this preset every time the program starts");
            tips.SetToolTip(ntripV1, "Try this when a caster connects but no data arrives");

            presets.SelectedIndexChanged += (s, e) => PresetChosen();
            add.Click += (s, e) => AddPreset();
            copy.Click += (s, e) => CopyPreset();
            rename.Click += (s, e) => RenamePreset();
            delete.Click += (s, e) => DeletePreset();
            host.Leave += (s, e) => TidyHost();
            search.Click += (s, e) => SearchMountPoints();
            showPassword.CheckedChanged += (s, e) => password.UseSystemPasswordChar = !showPassword.Checked;
            connectOnStart.CheckedChanged += (s, e) =>
            {
                if (loading)
                    return;
                store.ConnectOnStart = connectOnStart.Checked;
                store.Save();
            };
            connect.Click += (s, e) => ConnectOrDisconnect();
            close.Click += (s, e) => Close();
            timer.Tick += (s, e) => ShowStatus();

            AcceptButton = connect;
            CancelButton = close;

            ThemeManager.ApplyThemeTo(this);

            ShowPresets();
            ShowFields();
            ShowStatus();
            timer.Start();
        }

        private static void Row(TableLayoutPanel grid, string caption, Control field, Control extra)
        {
            var row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            if (caption != "")
                grid.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 10, 3) }, 0, row);

            grid.Controls.Add(field, 1, row);
            if (extra != null)
                grid.Controls.Add(extra, 2, row);
            else if ((field.Anchor & AnchorStyles.Right) != 0)
                grid.SetColumnSpan(field, 2);
        }

        private static void Span(TableLayoutPanel grid, Control control)
        {
            var row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(control, 0, row);
            grid.SetColumnSpan(control, 3);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            if (!anchored)
                return;

            // right edge under the button, kept on the screen
            var area = Screen.FromPoint(anchor).WorkingArea;
            var x = Math.Max(area.Left, Math.Min(anchor.X - Width, area.Right - Width));
            var y = Math.Max(area.Top, Math.Min(anchor.Y, area.Bottom - Height));
            StartPosition = FormStartPosition.Manual;
            Location = new Point(x, y);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            timer.Stop();
            SaveFields();
            store.Save();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                tips.Dispose();
            }

            base.Dispose(disposing);
        }

        private void ShowPresets()
        {
            loading = true;
            try
            {
                presets.Items.Clear();
                foreach (var preset in store.Presets)
                    presets.Items.Add(preset.Name);
                presets.SelectedItem = store.Active.Name;
            }
            finally
            {
                loading = false;
            }
        }

        private void ShowFields()
        {
            loading = true;
            try
            {
                editing = store.Active;
                host.Text = editing.Host;
                port.Text = editing.Port.ToString(CultureInfo.InvariantCulture);
                mount.Text = editing.MountPoint;
                user.Text = editing.Username;
                password.Text = editing.Password;
                ntripV1.Checked = editing.NtripV1;
                connectOnStart.Checked = store.ConnectOnStart;
            }
            finally
            {
                loading = false;
            }
        }

        /// <summary>Copies what is typed into the preset being edited.</summary>
        private void SaveFields()
        {
            if (editing == null)
                return;

            int? pastedPort;
            editing.Host = NtripPreset.CleanHost(host.Text, out pastedPort);

            int number;
            if (int.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number))
                editing.Port = number;
            else
                editing.Port = pastedPort ?? 0;

            editing.MountPoint = mount.Text.Trim().TrimStart('/');
            editing.Username = user.Text.Trim();
            editing.Password = password.Text;
            editing.NtripV1 = ntripV1.Checked;
        }

        private void TidyHost()
        {
            int? pastedPort;
            var cleaned = NtripPreset.CleanHost(host.Text, out pastedPort);
            if (cleaned != host.Text)
                host.Text = cleaned;
            if (pastedPort.HasValue)
                port.Text = pastedPort.Value.ToString(CultureInfo.InvariantCulture);
        }

        private void PresetChosen()
        {
            if (loading || presets.SelectedItem == null)
                return;

            SaveFields();
            store.ActiveName = (string) presets.SelectedItem;
            ShowFields();
            store.Save();
        }

        private void AddPreset()
        {
            SaveFields();
            store.Add();
            ShowPresets();
            ShowFields();
            store.Save();
            host.Focus();
        }

        private void CopyPreset()
        {
            SaveFields();
            store.Copy(editing);
            ShowPresets();
            ShowFields();
            store.Save();
        }

        private void RenamePreset()
        {
            var name = editing.Name;
            if (InputBox.Show("NTRIP", "Preset name", ref name) != DialogResult.OK)
                return;

            if (!store.Rename(editing, name))
            {
                MsgBox.CustomMessageBox.Show("Use a name that no other preset has.", "NTRIP");
                return;
            }

            ShowPresets();
            store.Save();
        }

        private void DeletePreset()
        {
            if (MsgBox.CustomMessageBox.Show("Delete the preset \"" + editing.Name + "\"?", "NTRIP",
                    MessageBoxButtons.YesNo) != DialogResult.Yes)
                return;

            store.Delete(editing);
            ShowPresets();
            ShowFields();
            store.Save();
        }

        private void SearchMountPoints()
        {
            SaveFields();
            if (editing.Host == "" || editing.Port < 1 || editing.Port > 65535)
            {
                MsgBox.CustomMessageBox.Show("Enter the caster's address and port first.", "NTRIP");
                return;
            }

            using (var picker = new NtripMountPointForm(editing.Host, editing.Port, editing.Username, editing.Password))
            {
                if (picker.ShowDialog(this) == DialogResult.OK && picker.Selected != null)
                    mount.Text = picker.Selected.Name;
            }
        }

        private void ConnectOrDisconnect()
        {
            var service = NtripService.Instance;
            if (service.IsRunning)
            {
                service.Stop();
            }
            else
            {
                TidyHost();
                SaveFields();
                store.Save();

                var problem = service.Start(editing);
                if (problem != null)
                    MsgBox.CustomMessageBox.Show(problem, "NTRIP");
            }

            ShowStatus();
        }

        private void ShowStatus()
        {
            var service = NtripService.Instance;
            var status = service.Status;
            var running = service.IsRunning;

            light.Colour = NtripMenuButton.LightColor(status);

            var text = NtripMenuButton.Describe(status);
            var firstBreak = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
            SetText(headline, firstBreak < 0 ? text : text.Substring(0, firstBreak));
            SetText(detail, firstBreak < 0 ? "" : text.Substring(firstBreak + Environment.NewLine.Length));
            SetText(vehicle, "Vehicle GPS: " + VehicleFix());
            SetText(connect, running ? "Disconnect" : "Connect");

            if (editable == running)
            {
                editable = !running;
                foreach (var control in new Control[] { presets, add, copy, rename, delete, host, port, mount, search, user, password, ntripV1 })
                    control.Enabled = editable;

                // Enter connects from any field, but must not drop a running connection by accident
                AcceptButton = editable ? connect : null;
            }
        }

        /// <summary>The round status light: red, yellow or green.</summary>
        private sealed class Light : Control
        {
            private Color colour = NtripMenuButton.Red;

            public Light()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                         ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                SetStyle(ControlStyles.Selectable, false);
                Size = new Size(15, 15);
                TabStop = false;
            }

            public Color Colour
            {
                get { return colour; }
                set
                {
                    if (colour == value)
                        return;
                    colour = value;
                    Invalidate();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(Parent != null ? Parent.BackColor : BackColor);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(colour))
                    e.Graphics.FillEllipse(brush, 1, 1, Width - 3, Height - 3);
            }
        }

        private static void SetText(Control control, string text)
        {
            if (control.Text != text)
                control.Text = text;
        }

        /// <summary>The vehicle's GPS fix in words, which is where working corrections show: RTK Float, then RTK Fixed.</summary>
        private static string VehicleFix()
        {
            try
            {
                var link = MainV2.comPort;
                if (link == null || link.BaseStream == null || !link.BaseStream.IsOpen)
                    return "no vehicle connected";

                switch ((int) link.MAV.cs.gpsstatus)
                {
                    case 0:
                        return "no GPS";
                    case 1:
                        return "no fix";
                    case 2:
                        return "2D fix";
                    case 3:
                        return "3D fix";
                    case 4:
                        return "DGPS";
                    case 5:
                        return "RTK Float";
                    case 6:
                        return "RTK Fixed";
                    default:
                        return "3D fix";
                }
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
#endif
