#if !LIB
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MissionPlanner.Utilities;

namespace MissionPlanner.Controls
{
    /// <summary>
    /// Lists the mount points a caster offers, nearest to the vehicle first when its position is known, and
    /// lets one be picked.
    /// </summary>
    public sealed class NtripMountPointForm : Form
    {
        private readonly string host;
        private readonly int port;
        private readonly string username;
        private readonly string password;

        private readonly TextBox filter = new TextBox { Width = 220, Margin = new Padding(0, 3, 12, 3) };
        private readonly Label summary = new Label { AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
        private readonly DataGridView grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            MultiSelect = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
            BorderStyle = BorderStyle.None,
            StandardTab = true
        };
        private readonly MyButton use = new MyButton { Text = "Use", Size = new Size(90, 26), Enabled = false };
        private readonly MyButton cancel = new MyButton { Text = "Cancel", Size = new Size(80, 26), Margin = new Padding(6, 3, 0, 3) };

        private List<NtripMountPoint> all = new List<NtripMountPoint>();
        private bool located;
        private bool closed;

        /// <summary>The mount point picked, once the window has closed with OK.</summary>
        public NtripMountPoint Selected { get; private set; }

        public NtripMountPointForm(string host, int port, string username, string password)
        {
            this.host = host;
            this.port = port;
            this.username = username;
            this.password = password;

            Text = "Mount points on " + host;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(820, 480);
            MinimumSize = new Size(560, 300);
            Padding = new Padding(12);

            AddColumn("name", "Mount point", 22, typeof(string));
            AddColumn("distance", "Distance (km)", 13, typeof(double)).DefaultCellStyle = new DataGridViewCellStyle
            {
                Format = "#,0.0",
                Alignment = DataGridViewContentAlignment.MiddleRight
            };
            AddColumn("place", "Location", 24, typeof(string));
            AddColumn("format", "Format", 11, typeof(string));
            AddColumn("systems", "Satellites", 17, typeof(string));
            AddColumn("position", "Needs position", 13, typeof(string));

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Padding = new Padding(0, 0, 0, 6)
            };
            top.Controls.Add(new Label { Text = "Find", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
            top.Controls.Add(filter);
            top.Controls.Add(summary);

            var bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Padding = new Padding(0, 8, 0, 0)
            };
            bottom.Controls.Add(cancel);
            bottom.Controls.Add(use);

            // the fill control goes in first so the docked edges are laid out around it
            Controls.Add(grid);
            Controls.Add(top);
            Controls.Add(bottom);

            filter.TextChanged += (s, e) => ShowRows();
            grid.SelectionChanged += (s, e) => use.Enabled = grid.SelectedRows.Count > 0;
            grid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex >= 0)
                    Pick();
            };
            grid.SortCompare += CompareCells;
            grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter)
                    return;
                e.Handled = true;
                Pick();
            };
            use.Click += (s, e) => Pick();
            cancel.Click += (s, e) => Close();

            AcceptButton = use;
            CancelButton = cancel;

            ThemeManager.ApplyThemeTo(this);

            summary.Text = "Asking " + host + " for its mount points...";
        }

        private DataGridViewColumn AddColumn(string name, string header, int weight, Type type)
        {
            var column = new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                FillWeight = weight,
                ValueType = type,
                SortMode = DataGridViewColumnSortMode.Automatic
            };
            grid.Columns.Add(column);
            return column;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            filter.Focus();
            Download();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closed = true;
            base.OnFormClosed(e);
        }

        private async void Download()
        {
            List<NtripMountPoint> list = null;
            string problem = null;

            try
            {
                list = await Task.Run(() => NtripSourceTable.Fetch(host, port, username, password));
            }
            catch (Exception ex)
            {
                problem = ex is NtripException ? ex.Message : "Could not get the list: " + ex.Message;
            }

            if (closed || IsDisposed)
                return;

            if (problem != null)
            {
                summary.Text = problem;
                return;
            }

            var position = NtripService.Instance.CurrentPosition();
            located = position != null;
            if (located)
                NtripSourceTable.SetDistances(list, position.Lat, position.Lng);

            all = located
                ? list.OrderBy(m => m.DistanceKm ?? double.MaxValue).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();

            ShowRows();
        }

        private void ShowRows()
        {
            var words = filter.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var matches = all.Where(m => words.All(w => Matches(m, w))).ToList();

            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();

                // rows go in the order the list is already in, so any earlier header sort no longer applies
                foreach (DataGridViewColumn column in grid.Columns)
                    column.HeaderCell.SortGlyphDirection = SortOrder.None;

                var rows = new DataGridViewRow[matches.Count];
                for (var i = 0; i < matches.Count; i++)
                {
                    var m = matches[i];
                    var row = new DataGridViewRow { Tag = m };
                    row.CreateCells(grid,
                        m.Name,
                        m.DistanceKm.HasValue ? (object) m.DistanceKm.Value : null,
                        Place(m),
                        m.Format,
                        m.NavSystems,
                        m.NeedsPosition ? "Yes" : "");
                    rows[i] = row;
                }

                grid.Rows.AddRange(rows);
            }
            finally
            {
                grid.ResumeLayout();
            }

            if (all.Count == 0)
                return;

            var count = matches.Count == all.Count
                ? all.Count.ToString("#,0", CultureInfo.CurrentCulture) + " mount points"
                : matches.Count.ToString("#,0", CultureInfo.CurrentCulture) + " of " +
                  all.Count.ToString("#,0", CultureInfo.CurrentCulture) + " mount points";
            summary.Text = located
                ? count + ", nearest to the vehicle first"
                : count + ". Connect the vehicle to see how far away each one is.";
        }

        private static bool Matches(NtripMountPoint m, string word)
        {
            return Contains(m.Name, word) || Contains(m.Identifier, word) || Contains(m.Country, word) ||
                   Contains(m.Network, word) || Contains(m.Format, word) || Contains(m.NavSystems, word);
        }

        private static bool Contains(string text, string word)
        {
            return text != null && text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Place(NtripMountPoint m)
        {
            if (m.Identifier == "")
                return m.Country;
            return m.Country == "" ? m.Identifier : m.Identifier + ", " + m.Country;
        }

        /// <summary>Sorts distances as numbers, with mount points of unknown distance after all the others.</summary>
        private void CompareCells(object sender, DataGridViewSortCompareEventArgs e)
        {
            if (e.Column.Name == "distance")
            {
                var a = e.CellValue1 is double ? (double) e.CellValue1 : double.MaxValue;
                var b = e.CellValue2 is double ? (double) e.CellValue2 : double.MaxValue;
                e.SortResult = a.CompareTo(b);
            }
            else
            {
                e.SortResult = string.Compare(Convert.ToString(e.CellValue1), Convert.ToString(e.CellValue2),
                    StringComparison.OrdinalIgnoreCase);
            }

            e.Handled = true;
        }

        private void Pick()
        {
            if (grid.SelectedRows.Count == 0)
                return;

            Selected = grid.SelectedRows[0].Tag as NtripMountPoint;
            if (Selected == null)
                return;

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
#endif
