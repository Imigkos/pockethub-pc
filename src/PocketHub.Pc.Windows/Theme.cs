using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace PocketHub.Pc.Windows;

/// <summary>
/// PocketHub's Midnight theme (the handheld's default) for WinForms, in the handheld's Signage voice: Barlow Condensed
/// for titles, Barlow for text. Plain painted controls, no animation and no timers of their own, so the window costs
/// nothing while it sits in the tray.
/// </summary>
internal static partial class Theme
{
    /// <summary>The page behind everything, the handheld's Midnight background.</summary>
    public static readonly Color Background = Color.FromArgb(0x0A, 0x11, 0x18);
    /// <summary>Settings panels: one step up from the page, quieter than the status stage.</summary>
    public static readonly Color Panel = Color.FromArgb(0x11, 0x1B, 0x23);
    /// <summary>The status stage and the handheld's card colour.</summary>
    public static readonly Color Surface = Color.FromArgb(0x18, 0x25, 0x2E);
    /// <summary>Tracks and fields inside a panel.</summary>
    public static readonly Color Well = Color.FromArgb(0x1A, 0x27, 0x30);
    /// <summary>Buttons you can press that aren't the main action.</summary>
    public static readonly Color Raised = Color.FromArgb(0x26, 0x33, 0x3B);
    public static readonly Color Hairline = Color.FromArgb(0x23, 0x31, 0x3A);
    public static readonly Color Accent = Color.FromArgb(0xD3, 0xF7, 0x79);
    public static readonly Color Secondary = Color.FromArgb(0x6F, 0xD8, 0xC4);
    public static readonly Color Glow = Color.FromArgb(0x24, 0x75, 0x69);
    public static readonly Color Foreground = Color.FromArgb(0xF2, 0xF4, 0xF7);
    public static readonly Color Muted = Color.FromArgb(0xA3, 0xAF, 0xBF);
    public static readonly Color Faint = Color.FromArgb(0x6E, 0x7C, 0x88);
    public static readonly Color Warning = Color.FromArgb(0xFF, 0xAA, 0x88);

    /// <summary>The one big line on the status stage.</summary>
    public static readonly Font Display = BundledFonts.Make("Barlow Condensed SemiBold", 25f, "Segoe UI Semibold", 20f);
    /// <summary>Panel titles.</summary>
    public static readonly Font Heading = BundledFonts.Make("Barlow Condensed SemiBold", 15.5f, "Segoe UI Semibold", 12.5f);
    public static readonly Font Body = BundledFonts.Make("Barlow", 10.5f, "Segoe UI", 10f);
    /// <summary>Buttons, names and anything you act on.</summary>
    public static readonly Font Strong = BundledFonts.Make("Barlow SemiBold", 10.5f, "Segoe UI Semibold", 10f);
    /// <summary>Supporting lines under a label.</summary>
    public static readonly Font Small = BundledFonts.Make("Barlow Medium", 9.5f, "Segoe UI", 9f);
    /// <summary>Large figures, such as the pairing code.</summary>
    public static readonly Font Numeral = BundledFonts.Make("Barlow Condensed SemiBold", 34f, "Segoe UI Semibold", 30f);

    public const int Radius = 16;

    public static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Dark title bar on Windows 10 20H1 and later. On Windows 11 the caption and border also take the page colours,
    /// and the window gets Windows 11's rounded corners, so the title bar reads as part of the window.
    /// Ignored where Windows doesn't support it.
    /// </summary>
    public static void DarkTitleBar(Form form)
    {
        var on = 1;
        _ = DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
        var caption = ColorRef(Background);
        _ = DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
        var text = ColorRef(Muted);
        _ = DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int));
        var border = ColorRef(Hairline);
        _ = DwmSetWindowAttribute(form.Handle, 34, ref border, sizeof(int));
        var round = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(form.Handle, 33, ref round, sizeof(int));
    }

    private static int ColorRef(Color c) => c.R | c.G << 8 | c.B << 16;

    /// <summary>
    /// One of the app's icons, embedded from the .ico files that tools/make_icons.py draws: "app" (the .exe, window and
    /// taskbar), "tray", "tray-live" (streaming) or "tray-alert" (needs a look). [size] picks the closest image in the
    /// file; the caller disposes the icon.
    /// </summary>
    public static Icon AppIcon(int size = 32, string name = "app")
    {
        using var stream = typeof(Theme).Assembly.GetManifestResourceStream($"PocketHub.{name}.ico")
            ?? throw new InvalidOperationException($"{name}.ico isn't embedded.");
        return new Icon(stream, size, size);
    }

    /// <summary>A text box drawn as a rounded field, with an accent outline while it has focus.</summary>
    public static Control Field(TextBox box) => new FieldFrame(box);

    public static Label Text(string text = "", Font? font = null, Color? color = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font ?? Body,
        ForeColor = color ?? Foreground,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 3, 0, 3),
        MaximumSize = new Size(440, 0),
    };

    public static TextBox Input(bool secret = false) => new()
    {
        BackColor = Well,
        ForeColor = Foreground,
        BorderStyle = BorderStyle.None,
        Font = Body,
        UseSystemPasswordChar = secret,
    };

    /// <summary>A link-styled label for small secondary actions.</summary>
    public static LinkLabel Link(string text, Color? background = null) => new()
    {
        Text = text,
        AutoSize = true,
        Font = Small,
        LinkColor = Secondary,
        ActiveLinkColor = Accent,
        VisitedLinkColor = Secondary,
        LinkBehavior = LinkBehavior.HoverUnderline,
        BackColor = background ?? Color.Transparent,
        Cursor = Cursors.Hand,
        Margin = new Padding(0, 3, 16, 3),
    };

    /// <summary>Mixes [a] toward [b] by [t] (0 to 1).</summary>
    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
}

/// <summary>
/// The handheld's typefaces, embedded in the exe. GDI+ draws from the private collection and GDI (TextRenderer, which
/// labels and buttons use) finds the same faces through AddFontMemResourceEx, both for this process only. If a face
/// can't load, the Segoe UI fallback keeps the window readable.
/// </summary>
internal static partial class BundledFonts
{
    private static readonly PrivateFontCollection Collection = new();

    static BundledFonts()
    {
        foreach (var name in new[] { "barlow_regular", "barlow_medium", "barlow_semibold", "barlow_condensed_semibold" })
        {
            try
            {
                using var stream = typeof(BundledFonts).Assembly.GetManifestResourceStream($"PocketHub.Fonts.{name}.ttf");
                if (stream is null) continue;
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                // Never freed: both font tables keep pointing at this memory for the life of the process.
                var memory = Marshal.AllocCoTaskMem(bytes.Length);
                Marshal.Copy(bytes, 0, memory, bytes.Length);
                Collection.AddMemoryFont(memory, bytes.Length);
                uint count = 0;
                _ = AddFontMemResourceEx(memory, (uint)bytes.Length, IntPtr.Zero, ref count);
            }
            catch (Exception e) when (e is IOException or ExternalException or ArgumentException)
            {
                // Fall back to Segoe UI for this face.
            }
        }
    }

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr AddFontMemResourceEx(IntPtr font, uint length, IntPtr reserved, ref uint fonts);

    public static Font Make(string family, float size, string fallback, float fallbackSize)
    {
        var found = Collection.Families.FirstOrDefault(f => f.Name == family);
        if (found is not null && found.IsStyleAvailable(FontStyle.Regular)) return new Font(found, size, FontStyle.Regular);
        return new Font(fallback, fallbackSize);
    }
}

/// <summary>The rounded frame around a borderless text box.</summary>
internal sealed class FieldFrame : Panel
{
    private readonly TextBox _box;

    public FieldFrame(TextBox box)
    {
        _box = box;
        DoubleBuffered = true;
        Size = new Size(440, box.PreferredHeight + 16);
        Margin = new Padding(0, 2, 0, 10);
        Padding = new Padding(12, 8, 12, 8);
        box.Dock = DockStyle.Fill;
        Controls.Add(box);
        box.Enter += (_, _) => Invalidate();
        box.Leave += (_, _) => Invalidate();
        Cursor = Cursors.IBeam;
        Click += (_, _) => box.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = Theme.Rounded(bounds, 10);
        using var fill = new SolidBrush(Theme.Well);
        g.FillPath(fill, path);
        using var pen = new Pen(_box.Focused ? Theme.Secondary : Theme.Hairline, _box.Focused ? 1.5f : 1f);
        g.DrawPath(pen, path);
    }
}

/// <summary>A settings panel: a rounded surface with a condensed title and, on the right, a short note such as a count.</summary>
internal sealed class Card : Panel
{
    private const int TitleTop = 15;

    private readonly string _title;
    private readonly Control _content;
    private int _minWidth = 470;
    private int _extraHeight;
    private string _badge = "";

    public Card(string title, Control content)
    {
        _title = title;
        _content = content;
        DoubleBuffered = true;
        BackColor = Theme.Background;
        Padding = new Padding(22, 50, 22, 18);
        Margin = new Padding(0, 0, 0, 12);
        content.BackColor = Theme.Panel;
        content.Location = new Point(Padding.Left, Padding.Top);
        Controls.Add(content);
        // Sized by hand from the content, so the rounded corners always show, also after rows appear or hide.
        content.SizeChanged += (_, _) => FitContent();
        FitContent();
    }

    /// <summary>Lets cards in one column share a width.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MinWidth
    {
        get => _minWidth;
        set
        {
            _minWidth = value;
            FitContent();
        }
    }

    public int ContentWidth => _content.Width + Padding.Horizontal;

    /// <summary>The height the content needs, before any stretching to line up with the other column.</summary>
    public int NaturalHeight => _content.Height + Padding.Vertical;

    /// <summary>Stretches the card so both columns end on the same line.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ExtraHeight
    {
        get => _extraHeight;
        set
        {
            if (_extraHeight == value) return;
            _extraHeight = Math.Max(0, value);
            FitContent();
        }
    }

    /// <summary>Short text on the right of the title, such as a count.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Badge
    {
        get => _badge;
        set
        {
            if (_badge == value) return;
            _badge = value;
            Invalidate();
        }
    }

    private void FitContent()
    {
        var size = new Size(Math.Max(_minWidth, ContentWidth), NaturalHeight + _extraHeight);
        if (Size != size) Size = size;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Radius))
        {
            using var fill = new SolidBrush(Theme.Panel);
            g.FillPath(fill, path);
            using var edge = new Pen(Theme.Hairline);
            g.DrawPath(edge, path);
        }
        TextRenderer.DrawText(g, _title, Theme.Heading, new Point(Padding.Left + 3, TitleTop), Theme.Foreground, TextFormatFlags.NoPadding);
        if (_badge.Length > 0)
        {
            var size = TextRenderer.MeasureText(g, _badge, Theme.Small, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, _badge, Theme.Small, new Point(Width - Padding.Right - size.Width, TitleTop + 6), Theme.Muted,
                TextFormatFlags.NoPadding);
        }
    }
}

/// <summary>
/// The status stage across the top of the window: the game on the PC (its box art when the library has it, else the
/// PocketHub mark), one line that says what the PC is doing, a detail line and the auto-sleep line. The handheld's
/// focus glow sits behind the art; while a stream runs the art also gets the lime focus ring.
/// </summary>
internal sealed class StatusStage : Panel
{
    private const int ArtWidth = 84;
    private const int ArtHeight = 112;
    private const int Inset = 20;

    private readonly Icon _mark;
    private Image? _art;
    private string _headline = "";
    private string _detail = "";
    private string _sleep = "";
    private Color _tone = Theme.Muted;
    private bool _live;
    private bool _sleepWarning;

    public StatusStage(Icon mark)
    {
        _mark = mark;
        DoubleBuffered = true;
        BackColor = Theme.Background;
        Height = ArtHeight + Inset * 2;
        Width = 960;
        Margin = new Padding(0, 0, 0, 12);
        Actions = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            BackColor = Theme.Surface,
            Margin = new Padding(0),
        };
        Controls.Add(Actions);
        Actions.SizeChanged += (_, _) => PlaceActions();
    }

    /// <summary>Buttons on the right of the stage, laid out from the right edge.</summary>
    public FlowLayoutPanel Actions { get; }

    private int TextLeft => Inset + ArtWidth + 24;

    public void SetState(string headline, string detail, Color tone, bool live)
    {
        if (_headline == headline && _detail == detail && _tone == tone && _live == live) return;
        (_headline, _detail, _tone, _live) = (headline, detail, tone, live);
        Invalidate();
    }

    public void SetSleep(string text, bool warning)
    {
        if (_sleep == text && _sleepWarning == warning) return;
        (_sleep, _sleepWarning) = (text, warning);
        Invalidate();
    }

    /// <summary>The box art to show, or null for the PocketHub mark. The stage takes ownership.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Image? Art
    {
        get => _art;
        set
        {
            if (ReferenceEquals(_art, value)) return;
            _art?.Dispose();
            _art = value;
            Invalidate();
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        PlaceActions();
        Invalidate();
    }

    private void PlaceActions()
    {
        // Size changes arrive from the base constructor too, before Actions exists.
        if (Actions is null) return;
        Actions.Location = new Point(Width - Inset - Actions.Width, Inset);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _art?.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        using var stage = Theme.Rounded(bounds, Theme.Radius + 4);
        using (var fill = new SolidBrush(Theme.Surface))
            g.FillPath(fill, stage);

        // The glow: a soft teal pool behind the art that fades into the stage, like the handheld's focus glow.
        g.SetClip(stage);
        var art = new Rectangle(Inset, Inset, ArtWidth, ArtHeight);
        var pool = Rectangle.Inflate(art, 150, 90);
        using (var glowPath = new GraphicsPath())
        {
            glowPath.AddEllipse(pool);
            using var glow = new PathGradientBrush(glowPath)
            {
                CenterColor = Color.FromArgb(_live ? 150 : 115, Theme.Glow),
                SurroundColors = [Color.FromArgb(0, Theme.Glow)],
                CenterPoint = new PointF(art.X + art.Width / 2f, art.Y + art.Height / 2f),
            };
            g.FillEllipse(glow, pool);
        }
        g.ResetClip();

        using (var artPath = Theme.Rounded(art, 10))
        {
            if (_art is not null)
            {
                g.SetClip(artPath);
                DrawCover(g, _art, art);
                g.ResetClip();
            }
            else
            {
                using var tile = new SolidBrush(Theme.Mix(Theme.Surface, Theme.Background, 0.55f));
                g.FillPath(tile, artPath);
                var mark = new Rectangle(art.X + (art.Width - 56) / 2, art.Y + (art.Height - 56) / 2, 56, 56);
                g.DrawIcon(_mark, mark);
            }
            using var edge = new Pen(Color.FromArgb(40, Color.White));
            g.DrawPath(edge, artPath);
        }
        if (_live)
        {
            using var ringPath = Theme.Rounded(Rectangle.Inflate(art, 4, 4), 13);
            using var ring = new Pen(Theme.Accent, 2f);
            g.DrawPath(ring, ringPath);
        }

        var right = Actions.Visible && Actions.Width > 0 ? Actions.Left - 16 : Width - Inset;
        var textWidth = Math.Max(80, right - TextLeft);
        var y = Inset + 2;
        // The status dot sits on the headline's cap height, so the state reads before the words do.
        var headlineHeight = TextRenderer.MeasureText(g, "Hg", Theme.Display, Size.Empty, TextFormatFlags.NoPadding).Height;
        using (var dot = new SolidBrush(_tone))
            g.FillEllipse(dot, TextLeft, y + headlineHeight / 2 - 4, 10, 10);
        TextRenderer.DrawText(g, _headline, Theme.Display, new Rectangle(TextLeft + 20, y, textWidth - 20, headlineHeight + 4),
            Theme.Foreground, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        y += headlineHeight + 8;
        TextRenderer.DrawText(g, _detail, Theme.Body, new Rectangle(TextLeft, y, Width - Inset - TextLeft, 44),
            Theme.Muted, TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);

        // The auto-sleep line sits on the art's baseline, under a hairline.
        var sleepY = art.Bottom - 20;
        using (var rule = new Pen(Theme.Hairline))
            g.DrawLine(rule, TextLeft, sleepY - 12, Width - Inset, sleepY - 12);
        DrawMoon(g, new Rectangle(TextLeft, sleepY + 1, 14, 14), _sleepWarning ? Theme.Warning : Theme.Faint);
        TextRenderer.DrawText(g, _sleep, Theme.Small, new Point(TextLeft + 22, sleepY), _sleepWarning ? Theme.Warning : Theme.Muted,
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    /// <summary>Fills [box] with the art, cropped from the centre like the handheld's library tiles.</summary>
    private static void DrawCover(Graphics g, Image image, Rectangle box)
    {
        var scale = Math.Max(box.Width / (float)image.Width, box.Height / (float)image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        g.DrawImage(image, box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
    }

    /// <summary>A crescent: the sleep glyph.</summary>
    private static void DrawMoon(Graphics g, Rectangle box, Color color)
    {
        using var moon = new GraphicsPath();
        moon.AddEllipse(box);
        using var bite = new GraphicsPath();
        bite.AddEllipse(box.X + box.Width * 0.38f, box.Y - box.Height * 0.22f, box.Width, box.Height);
        using var region = new Region(moon);
        region.Exclude(bite);
        using var brush = new SolidBrush(color);
        g.FillRegion(brush, region);
    }
}

/// <summary>A flat rounded button. Primary buttons fill with the accent, like the handheld's main action; quiet ones
/// only show a fill under the pointer, for actions that shouldn't draw the eye (Remove).</summary>
internal sealed class PillButton : Button
{
    private bool _hover;

    public PillButton(string text, bool primary = false, bool quiet = false)
    {
        Text = text;
        Primary = primary;
        Quiet = quiet;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Font = Theme.Strong;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14, 6, 14, 6);
        Margin = new Padding(0, 4, 8, 4);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.Transparent;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Primary { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Quiet { get; set; }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var back = Parent?.BackColor ?? Theme.Panel;
        g.Clear(back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rest = Quiet ? back : Theme.Raised;
        var fillColor = !Enabled ? Theme.Mix(back, Theme.Raised, 0.6f)
            : Primary ? (_hover ? Theme.Mix(Theme.Accent, Color.White, 0.25f) : Theme.Accent)
            : _hover ? Theme.Mix(Theme.Raised, Theme.Foreground, 0.12f) : rest;
        var textColor = !Enabled ? Theme.Faint : Primary ? Theme.Background : Quiet && !_hover ? Theme.Muted : Theme.Foreground;
        using var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2);
        using (var fill = new SolidBrush(fillColor))
            g.FillPath(fill, path);
        if (Focused && ShowFocusCues)
        {
            using var ringPath = Theme.Rounded(new Rectangle(1, 1, Width - 3, Height - 3), Height / 2 - 1);
            using var ring = new Pen(Theme.Secondary, 2f);
            g.DrawPath(ring, ringPath);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

/// <summary>
/// A row of choices on one track, the chosen one lit with the accent. Arrow keys move the choice while it has focus.
/// </summary>
internal sealed class Segmented : Control
{
    private const int SegmentPadding = 18;

    private readonly (string Text, int Value)[] _choices;
    private int _selected;
    private int _hover = -1;
    private int[] _edges = [];

    public Segmented(params (string Text, int Value)[] choices)
    {
        _choices = choices;
        Font = Theme.Strong;
        Height = 38;
        Margin = new Padding(0, 6, 0, 8);
        TabStop = true;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
        MeasureSegments();
    }

    public event Action<int>? Chosen;

    /// <summary>The value of the lit choice; one that isn't offered lights nothing.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _selected >= 0 ? _choices[_selected].Value : -1;
        set
        {
            var index = Array.FindIndex(_choices, c => c.Value == value);
            if (index == _selected) return;
            _selected = index;
            Invalidate();
        }
    }

    private void MeasureSegments()
    {
        _edges = new int[_choices.Length + 1];
        var x = 3;
        for (var i = 0; i < _choices.Length; i++)
        {
            _edges[i] = x;
            x += TextRenderer.MeasureText(_choices[i].Text, Font).Width + SegmentPadding * 2;
        }
        _edges[^1] = x;
        Width = x + 3;
    }

    private int IndexAt(int x)
    {
        for (var i = 0; i < _choices.Length; i++)
            if (x >= _edges[i] && x < _edges[i + 1]) return i;
        return -1;
    }

    private void Choose(int index)
    {
        if (index < 0 || index >= _choices.Length) return;
        _selected = index;
        Invalidate();
        Chosen?.Invoke(_choices[index].Value);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hover = IndexAt(e.X);
        if (hover != _hover)
        {
            _hover = hover;
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = -1;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        if (e.Button == MouseButtons.Left) Choose(IndexAt(e.X));
        base.OnMouseDown(e);
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Left) Choose(Math.Max(0, _selected - 1));
        else if (e.KeyCode == Keys.Right) Choose(Math.Min(_choices.Length - 1, _selected + 1));
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var track = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
        {
            using var fill = new SolidBrush(Theme.Well);
            g.FillPath(fill, track);
            using var edge = new Pen(Focused && ShowFocusCues ? Theme.Secondary : Theme.Hairline, Focused && ShowFocusCues ? 2f : 1f);
            g.DrawPath(edge, track);
        }
        for (var i = 0; i < _choices.Length; i++)
        {
            var segment = new Rectangle(_edges[i], 3, _edges[i + 1] - _edges[i], Height - 7);
            var lit = i == _selected;
            if (lit || i == _hover)
            {
                using var pill = Theme.Rounded(segment, segment.Height / 2);
                using var fill = new SolidBrush(lit ? Theme.Accent : Theme.Raised);
                g.FillPath(fill, pill);
            }
            TextRenderer.DrawText(g, _choices[i].Text, Font, segment, lit ? Theme.Background : Theme.Foreground,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}

/// <summary>An on/off switch with its label, drawn instead of a check box.</summary>
internal sealed class Toggle : CheckBox
{
    private const int TrackWidth = 40;
    private const int TrackHeight = 22;

    private bool _hover;

    public Toggle(string text)
    {
        Text = text;
        Font = Theme.Body;
        ForeColor = Theme.Foreground;
        AutoSize = false;
        Height = 34;
        Width = 440;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 2, 0, 2);
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Panel);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var y = (Height - TrackHeight) / 2;
        var track = new Rectangle(1, y, TrackWidth, TrackHeight);
        var trackColor = Checked ? Theme.Accent : Theme.Raised;
        if (_hover && Enabled) trackColor = Theme.Mix(trackColor, Color.White, Checked ? 0.2f : 0.1f);
        using (var path = Theme.Rounded(track, TrackHeight / 2))
        using (var fill = new SolidBrush(trackColor))
            g.FillPath(fill, path);
        var knob = Checked
            ? new Rectangle(track.Right - TrackHeight + 4, y + 4, TrackHeight - 8, TrackHeight - 8)
            : new Rectangle(track.X + 4, y + 4, TrackHeight - 8, TrackHeight - 8);
        using (var knobBrush = new SolidBrush(Checked ? Theme.Background : Theme.Muted))
            g.FillEllipse(knobBrush, knob);
        if (Focused && ShowFocusCues)
        {
            using var ring = new Pen(Theme.Secondary, 2f);
            using var path = Theme.Rounded(Rectangle.Inflate(track, 2, 2), TrackHeight / 2 + 2);
            g.DrawPath(ring, path);
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(TrackWidth + 14, 0, Width - TrackWidth - 14, Height),
            Enabled ? ForeColor : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>A small coloured dot that says good, waiting or bad at a glance.</summary>
internal sealed class StatusDot : Control
{
    private Color _color = Theme.Muted;

    public StatusDot()
    {
        Size = new Size(12, 12);
        Margin = new Padding(0, 8, 10, 0);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DotColor
    {
        get => _color;
        set
        {
            if (_color == value) return;
            _color = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(_color);
        e.Graphics.FillEllipse(brush, 1, 1, Width - 3, Height - 3);
    }
}

/// <summary>A paired handheld's glyph: a small landscape handheld with its screen lit teal.</summary>
internal sealed class HandheldGlyph : Control
{
    public HandheldGlyph()
    {
        Size = new Size(40, 28);
        Margin = new Padding(0, 4, 12, 0);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var body = Theme.Rounded(new Rectangle(0, 2, Width - 1, Height - 5), 9))
        using (var fill = new SolidBrush(Theme.Raised))
            g.FillPath(fill, body);
        using (var screen = Theme.Rounded(new Rectangle(10, 6, Width - 21, Height - 13), 2))
        using (var lit = new SolidBrush(Theme.Secondary))
            g.FillPath(lit, screen);
        using var stick = new SolidBrush(Theme.Faint);
        g.FillEllipse(stick, 3, Height / 2 - 3, 4, 4);
        g.FillEllipse(stick, Width - 8, Height / 2 - 3, 4, 4);
    }
}

/// <summary>A thin rounded bar that fills from 0 to 1, drawn only when its value changes.</summary>
internal sealed class ThinBar : Control
{
    private float _value;

    public ThinBar()
    {
        Size = new Size(300, 6);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float Value
    {
        get => _value;
        set
        {
            value = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(_value - value) < 0.001f) return;
            _value = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
        using (var track = new SolidBrush(Theme.Raised))
            g.FillPath(track, path);
        var filled = (int)Math.Round((Width - 1) * _value);
        if (filled < Height) return;
        using (var path = Theme.Rounded(new Rectangle(0, 0, filled, Height - 1), Height / 2))
        using (var fill = new SolidBrush(Theme.Secondary))
            g.FillPath(fill, path);
    }
}

/// <summary>Midnight colours for the tray menu, instead of the light system menu.</summary>
internal sealed class MidnightMenuRenderer() : ToolStripProfessionalRenderer(new MidnightMenuColors())
{
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Foreground : Theme.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Theme.Rounded(new Rectangle(4, 1, e.Item.Width - 9, e.Item.Height - 3), 6);
        using var fill = new SolidBrush(Theme.Raised);
        g.FillPath(fill, path);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Theme.Hairline);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }

    private sealed class MidnightMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Panel;
        public override Color ImageMarginGradientBegin => Theme.Panel;
        public override Color ImageMarginGradientMiddle => Theme.Panel;
        public override Color ImageMarginGradientEnd => Theme.Panel;
        public override Color MenuBorder => Theme.Hairline;
        public override Color MenuItemBorder => Theme.Raised;
        public override Color MenuItemSelected => Theme.Raised;
        public override Color MenuItemSelectedGradientBegin => Theme.Raised;
        public override Color MenuItemSelectedGradientEnd => Theme.Raised;
        public override Color SeparatorDark => Theme.Hairline;
        public override Color SeparatorLight => Theme.Hairline;
    }
}
