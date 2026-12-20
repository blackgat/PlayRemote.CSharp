using System.Drawing.Drawing2D;
using PlayRemote.Core;

namespace PlayRemote.UI;

/// <summary>遙控器圖（assets/remote.png，沒有就畫示意圖）；按下的鍵會短暫亮起，點圖上的鍵會選到對應卡片。</summary>
internal sealed class RemoteView : Control
{
    // 鍵名 → (x, y, 半徑)，相對於圖寬 / 圖高的比例
    private static readonly Dictionary<string, (float x, float y, float r)> Hotspots = new()
    {
        ["up"] = (0.502f, 0.081f, 0.05f), ["down"] = (0.502f, 0.242f, 0.05f), ["left"] = (0.345f, 0.162f, 0.05f),
        ["right"] = (0.660f, 0.162f, 0.05f), ["ok"] = (0.502f, 0.162f, 0.065f),
        ["back"] = (0.350f, 0.336f, 0.055f), ["home"] = (0.502f, 0.336f, 0.055f), ["power"] = (0.655f, 0.336f, 0.055f),
        ["1"] = (0.350f, 0.414f, 0.05f), ["2"] = (0.502f, 0.414f, 0.05f), ["3"] = (0.655f, 0.414f, 0.05f),
        ["4"] = (0.350f, 0.475f, 0.05f), ["5"] = (0.502f, 0.475f, 0.05f), ["6"] = (0.655f, 0.475f, 0.05f),
        ["7"] = (0.350f, 0.535f, 0.05f), ["8"] = (0.502f, 0.535f, 0.05f), ["9"] = (0.655f, 0.535f, 0.05f),
        ["menu"] = (0.350f, 0.598f, 0.05f), ["0"] = (0.502f, 0.598f, 0.05f), ["backspace"] = (0.655f, 0.598f, 0.05f),
        ["mouse"] = (0.350f, 0.682f, 0.055f), ["voice"] = (0.655f, 0.682f, 0.055f),
        ["blue"] = (0.502f, 0.780f, 0.06f), ["green"] = (0.374f, 0.838f, 0.06f), ["red"] = (0.630f, 0.838f, 0.06f),
        ["yellow"] = (0.502f, 0.904f, 0.06f),
    };

    private readonly Image? _image;
    private readonly HashSet<string> _active = [];
    private readonly Dictionary<string, System.Windows.Forms.Timer> _timers = [];
    private string? _hover;

    public event Action<string>? SpotClicked;

    public RemoteView()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        MinimumSize = new Size(200, 520);
        var path = AppPaths.Asset("remote.png");
        if (File.Exists(path))
        {
            using var tmp = Image.FromFile(path);
            _image = new Bitmap(tmp);
        }
    }

    public void Flash(string name)
    {
        _active.Add(name);
        Invalidate();
        if (!_timers.TryGetValue(name, out var t))
        {
            t = new System.Windows.Forms.Timer { Interval = 350 };
            t.Tick += (_, _) =>
            {
                t.Stop();
                _active.Remove(name);
                Invalidate();
            };
            _timers[name] = t;
        }
        t.Stop();
        t.Start();
    }

    private RectangleF Geometry()
    {
        if (_image == null) return new RectangleF(0, 0, Width, Height);
        float scale = Math.Min((float)Width / _image.Width, (float)Height / _image.Height);
        float w = _image.Width * scale, h = _image.Height * scale;
        return new RectangleF((Width - w) / 2, (Height - h) / 2, w, h);
    }

    private RectangleF SpotRect(string name)
    {
        var g = Geometry();
        var (x, y, r) = Hotspots[name];
        float rr = r * g.Width;
        return new RectangleF(g.X + x * g.Width - rr, g.Y + y * g.Height - rr, 2 * rr, 2 * rr);
    }

    private string? Hit(Point p) => Hotspots.Keys.FirstOrDefault(n => SpotRect(n).Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var h = Hit(e.Location);
        if (h != _hover)
        {
            _hover = h;
            Cursor = h != null ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover != null)
        {
            _hover = null;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var h = Hit(e.Location);
        if (h != null)
        {
            Flash(h);
            SpotClicked?.Invoke(h);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var geo = Geometry();
        if (_image != null)
        {
            g.DrawImage(_image, geo);
        }
        else
        {
            using var pen = new Pen(Color.FromArgb(0xb8, 0xb8, 0xbd), 1.5f);
            using var brush = new SolidBrush(Color.FromArgb(0xfa, 0xfa, 0xfa));
            var r = RectangleF.Inflate(geo, -10, -5);
            using var path = RoundRect(r, 60);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }
        foreach (var name in Hotspots.Keys)
        {
            bool active = _active.Contains(name);
            if (!active && name != _hover) continue;
            var rc = SpotRect(name);
            using var fill = new SolidBrush(Color.FromArgb(active ? 90 : 40, 79, 140, 255));
            using var pen = new Pen(Color.FromArgb(79, 140, 255), 3);
            g.FillEllipse(fill, rc);
            g.DrawEllipse(pen, rc);
        }
    }

    internal static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d <= 0)
        {
            p.AddRectangle(r);
            return p;
        }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var t in _timers.Values) t.Dispose();
            _image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
