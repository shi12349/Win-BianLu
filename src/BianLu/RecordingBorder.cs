using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace BianLu;

/// <summary>Four tiny click-through topmost windows forming a thin outline around a region being recorded.</summary>
public sealed class RecordingBorder : IDisposable
{
    private readonly List<BorderForm> _forms = new();
    private bool _disposed;

    public RecordingBorder(Rectangle region)
    {
        if (region.Width < 8 || region.Height < 8) return;
        double scale = Math.Max(1.0, Native.GetScale(Native.GetDesktopWindow()));
        int t = Math.Max(2, (int)Math.Round(2 * scale));
        Color active = Color.FromArgb(255, 255, 93, 104);
        var rects = new[]
        {
            new Rectangle(region.Left - t, region.Top - t, region.Width + 2 * t, t),
            new Rectangle(region.Left - t, region.Bottom, region.Width + 2 * t, t),
            new Rectangle(region.Left - t, region.Top, t, region.Height),
            new Rectangle(region.Right, region.Top, t, region.Height),
        };
        foreach (var r in rects)
        {
            try
            {
                var form = new BorderForm(r, active);
                _forms.Add(form);
                form.Show();
                Native.SetWindowDisplayAffinity(form.Handle, Native.WDA_EXCLUDEFROMCAPTURE);
            }
            catch (Exception ex)
            {
                Log.Warn("无法显示录制区域边框：" + ex.Message);
            }
        }
    }

    public void SetPaused(bool paused)
    {
        if (_disposed) return;
        Color color = paused ? Color.FromArgb(255, 244, 178, 76) : Color.FromArgb(255, 255, 93, 104);
        foreach (var f in _forms)
        {
            try { f.BackColor = color; } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var f in _forms)
        {
            try { f.Close(); f.Dispose(); } catch { }
        }
        _forms.Clear();
    }

    private sealed class BorderForm : Form
    {
        public BorderForm(Rectangle bounds, Color color)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            ShowInTaskbar = false;
            TopMost = true;
            ControlBox = false;
            MinimizeBox = false;
            MaximizeBox = false;
            BackColor = color;
            Text = "";
            Cursor = Cursors.Default;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT: mouse events pass through
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return cp;
            }
        }
    }
}
