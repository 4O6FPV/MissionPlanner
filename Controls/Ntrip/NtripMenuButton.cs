#if !LIB
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using log4net;
using MissionPlanner.Utilities;

namespace MissionPlanner.Controls
{
    /// <summary>
    /// The NTRIP button in the main menu bar. Its light is red when not connected, yellow while connecting,
    /// reconnecting or waiting for data, and green while corrections are arriving. Clicking it opens the
    /// NTRIP window.
    /// </summary>
    public static class NtripMenuButton
    {
        public static readonly Color Red = Color.FromArgb(0xE0, 0x3C, 0x3C);
        public static readonly Color Yellow = Color.FromArgb(0xF2, 0xC0, 0x30);
        public static readonly Color Green = Color.FromArgb(0x3C, 0xC0, 0x58);

        private static readonly ILog log = LogManager.GetLogger(typeof(NtripMenuButton));

        private static ToolStripButton button;
        private static System.Windows.Forms.Timer timer;
        private static Size iconSize = new Size(32, 32);
        private static Color shownLight = Color.Empty;
        private static Color shownText = Color.Empty;
        private static bool startChecked;

        /// <summary>
        /// Adds the button to the menu bar, just before <paramref name="neighbour"/> in the bar's item order
        /// and the size of <paramref name="sizeLike"/>. A failure here is logged and leaves the bar as it was.
        /// </summary>
        public static void Attach(ToolStrip menu, ToolStripItem neighbour, ToolStripItem sizeLike)
        {
            if (button != null || menu == null)
                return;

            try
            {
                var size = sizeLike != null && sizeLike.Width > 0 && sizeLike.Height > 0
                    ? new Size(sizeLike.Width + 5, sizeLike.Height)
                    : new Size(60, menu.Height > 0 ? menu.Height : 58);

                if (menu.ImageScalingSize.Width >= 16 && menu.ImageScalingSize.Height >= 16)
                    iconSize = menu.ImageScalingSize;

                var item = new ToolStripButton
                {
                    Name = "MenuNtrip",
                    Text = "NTRIP",
                    Alignment = ToolStripItemAlignment.Right,
                    AutoSize = false,
                    Size = size,
                    Margin = new Padding(0),
                    TextAlign = ContentAlignment.BottomCenter,
                    TextImageRelation = TextImageRelation.ImageAboveText,
                    ImageScaling = ToolStripItemImageScaling.None,
                    DisplayStyle = ToolStripItemDisplayStyle.ImageAndText,
                    AutoToolTip = false,
                    BackColor = Color.Transparent
                };
                item.Click += (s, e) => NtripForm.ShowWindow(item);

                var index = neighbour == null ? -1 : menu.Items.IndexOf(neighbour);
                if (index >= 0)
                    menu.Items.Insert(index, item);
                else
                    menu.Items.Add(item);

                button = item;

                timer = new System.Windows.Forms.Timer { Interval = 500 };
                timer.Tick += (s, e) => Refresh();
                timer.Start();

                Refresh();
            }
            catch (Exception ex)
            {
                log.Error("NTRIP button", ex);
            }
        }

        /// <summary>The light for a status: red, yellow or green, as on the button.</summary>
        public static Color LightColor(NtripStatus status)
        {
            switch (status.State)
            {
                case NtripState.Connected:
                    return status.Receiving ? Green : Yellow;
                case NtripState.Connecting:
                case NtripState.Reconnecting:
                    return Yellow;
                default:
                    return Red;
            }
        }

        /// <summary>Everything there is to say about a status, a line each, for a tooltip or a label.</summary>
        public static string Describe(NtripStatus status)
        {
            var text = status.Summary;

            if (status.Message != "")
                text += Environment.NewLine + status.Message;

            if (status.State == NtripState.Connected && status.Receiving)
            {
                text += Environment.NewLine +
                        (status.BytesPerSecond / 1000.0).ToString("0.0", CultureInfo.CurrentCulture) + " kB/s";
                if (status.MessageTypes != "")
                    text += ", RTCM " + status.MessageTypes;
            }

            if (status.TooLarge > 0)
                text += Environment.NewLine + status.TooLarge.ToString(CultureInfo.CurrentCulture) +
                        " messages were too long for MAVLink and were skipped.";

            return text;
        }

        private static void Refresh()
        {
            if (button == null || button.IsDisposed)
                return;

            try
            {
                // the timer first ticks once the main window is up, which is the moment to connect on start
                if (!startChecked && timer != null && MainV2.instance != null && MainV2.instance.IsHandleCreated)
                {
                    startChecked = true;
                    NtripService.ConnectOnStart();
                }

                var status = NtripService.Instance.Status;
                var light = LightColor(status);
                var text = ThemeManager.TextColor;

                if (light != shownLight || text != shownText)
                {
                    var old = button.Image;
                    button.Image = Draw(iconSize, light, text);
                    button.ForeColor = text;
                    if (old != null)
                        old.Dispose();
                    shownLight = light;
                    shownText = text;
                }

                var tip = "NTRIP: " + Describe(status);
                if (button.ToolTipText != tip)
                    button.ToolTipText = tip;
            }
            catch (Exception ex)
            {
                log.Debug(ex);
            }
        }

        /// <summary>A light with radio waves either side of it.</summary>
        public static Bitmap Draw(Size size, Color light, Color waves)
        {
            var image = new Bitmap(size.Width, size.Height);
            using (var g = Graphics.FromImage(image))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                // drawn for a 32 pixel square and scaled to whatever the bar uses
                var scale = Math.Min(size.Width, size.Height) / 32f;
                var cx = size.Width / 2f;
                var cy = size.Height / 2f;

                using (var pen = new Pen(waves, 2f * scale))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    foreach (var radius in new[] { 10f * scale, 14.5f * scale })
                    {
                        var box = new RectangleF(cx - radius, cy - radius, radius * 2, radius * 2);
                        g.DrawArc(pen, box, -38, 76);
                        g.DrawArc(pen, box, 142, 76);
                    }
                }

                var dot = 6f * scale;
                using (var brush = new SolidBrush(light))
                    g.FillEllipse(brush, cx - dot, cy - dot, dot * 2, dot * 2);
                using (var pen = new Pen(Color.FromArgb(110, waves), scale))
                    g.DrawEllipse(pen, cx - dot, cy - dot, dot * 2, dot * 2);
            }

            return image;
        }
    }
}
#endif
