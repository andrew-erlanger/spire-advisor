using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>One row of the recommendation list.</summary>
public struct HudRow
{
    public string Text;
    public double Prob;
    public double DeltaLogit;
    public bool Banned;
    public bool Best;
    public bool Pending;
}

/// <summary>
/// The in-game overlay: a CanvasLayer above the game UI with one dark, gold-trimmed panel (or platinum-cyan frosted
/// lab theme on beta builds) in the style of the game's own tooltips. No node subclass (a mod assembly has no Godot
/// script glue): plain engine nodes, built once, updated in place; dragging through the panel's gui_input signal.
/// Supports clickable handheld/touch controls (Details, Fold to clickable mini-pill, Settings) and viewport-clamped
/// row scrolling at any scale.
/// </summary>
public sealed class Hud : IDisposable
{
    public static readonly Color Gold = new Color(0.08f, 0.95f, 0.71f);       // Matrix Emerald-Cyan
    public static readonly Color GoldDim = new Color(0.22f, 0.68f, 0.62f);    // Muted Cyber Teal
    public static readonly Color Cyan = new Color(0.22f, 0.74f, 0.97f);       // Electric Cyan
    public static readonly Color Magenta = new Color(0.91f, 0.47f, 0.98f);    // Cyber Magenta (HOLD)
    public static readonly Color Cream = new Color(0.92f, 0.97f, 0.99f);      // Crisp Ice White
    public static readonly Color Muted = new Color(0.54f, 0.65f, 0.74f);      // Slate Telemetry
    public static readonly Color Good = new Color(0.18f, 0.95f, 0.62f);       // Neon Emerald
    public static readonly Color Mid = new Color(0.98f, 0.76f, 0.22f);        // Electric Amber
    public static readonly Color Bad = new Color(0.98f, 0.36f, 0.48f);        // Neon Rose

    // Refined premium palette for Beta / RC / Experimental builds (v1.9.0).
    public static readonly Color BetaAccent = new Color(0.56f, 0.86f, 0.95f);
    public static readonly Color BetaAccentDim = new Color(0.44f, 0.68f, 0.78f);
    public static readonly Color BetaPanelBg = new Color(0.040f, 0.054f, 0.078f, 0.91f);
    public static readonly Color StablePanelBg = new Color(0.024f, 0.047f, 0.086f, 0.91f);

    public static Color ThemeAccent => Entry.IsBetaVersion ? BetaAccent : Gold;
    public static Color ThemeAccentDim => Entry.IsBetaVersion ? BetaAccentDim : GoldDim;
    public static Color ThemePanelBg => Entry.IsBetaVersion ? BetaPanelBg : StablePanelBg;

    private static readonly Color BarBack = new Color(0.15f, 0.30f, 0.42f, 0.28f);
    private static readonly Color BarFill = new Color(0.22f, 0.74f, 0.97f, 0.90f);
    private static readonly Color BarBest = new Color(0.08f, 0.95f, 0.71f, 1f);
    private static readonly Color BarBestBeta = new Color(0.56f, 0.86f, 0.95f, 1f);

    /// <summary>The game's own fonts for the HUD (FontManager substitutes for zhs etc.); null = the project theme's default.</summary>
    public static Font? BodyFont, BoldFont;

    private const int MaxRows = 16;
    private const float BarWidth = 120f;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly VBoxContainer _expandedRoot;
    private readonly HBoxContainer _miniBar;
    private readonly Label _miniWin;
    private readonly Button _miniExpandBtn;
    private readonly Button _miniSettingsBtn;

    private readonly Label _title;
    private readonly Label _versionTag;
    private readonly Label _model;
    private readonly Button _detailBtn;
    private readonly Button _collapseBtn;
    private readonly Button _settingsBtn;
    private readonly StyleBoxFlat _headerBtnNormal;
    private readonly StyleBoxFlat _headerBtnActive;
    private readonly Label _win;
    private readonly Label _value;
    private readonly Label _hp;
    private readonly Label _floors;
    private readonly Label _latency;
    private readonly Label _confBadge;
    private readonly Control _sparkCanvas;
    private readonly Label _sparkDelta;
    private readonly List<double> _vHistory = new List<double>(48);
    private readonly Label _teamStrip;
    private readonly Label _context;
    private readonly PanelContainer _warningPanel;
    private readonly StyleBoxFlat _warningStyle;
    private readonly Label _warning;
    private bool _warningSevere;
    private readonly Label _status;
    private readonly HFlowContainer _actionBar;
    private readonly Button[] _actionBtns = new Button[3];
    private readonly Action?[] _actionHandlers = new Action?[3];
    private string _actionSignature = "";
    private readonly ScrollContainer _rowsScroll;
    private readonly VBoxContainer _rows;
    private readonly List<RowNodes> _rowNodes = new List<RowNodes>(MaxRows);
    private readonly Label _extraHeader;
    private readonly Label _footer;
    private readonly float _scale;
    private bool _dragging;
    private Vector2 _dragOffset;
    private int _visibleRowCount;
    private double? _lastPwin;
    private string _detailKey = "F7";
    private string _toggleKey = "F8";
    private string _settingsKey = "F11";

    public bool Detailed { get; private set; }

    public bool Collapsed { get; private set; }

    public bool Visible => _layer.Visible;

    /// <summary>Called with the new position after a drag ends.</summary>
    public Action<Vector2>? Moved;

    /// <summary>Called when the user clicks the HUD header's Settings button.</summary>
    public Action? OpenSettings;

    /// <summary>Called when the user clicks the HUD header's Details button.</summary>
    public Action? DetailToggled;

    /// <summary>Called when the user collapses or expands the HUD mini-pill.</summary>
    public Action<bool>? CollapsedChanged;

    private sealed class RowNodes
    {
        public PanelContainer Root = null!;
        public StyleBoxFlat Style = null!;
        public Label Rank = null!;
        public Label Text = null!;
        public ColorRect Fill = null!;
        public Label Pct = null!;
        public Label Delta = null!;
    }

    public Hud(Node parent, float scale, Vector2 position, bool visible, bool detailed, bool collapsed = false)
    {
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        Detailed = detailed;
        Collapsed = collapsed;
        Color accent = ThemeAccent;
        Color accentDim = ThemeAccentDim;

        _layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorHud" };
        parent.AddChild(_layer);
        _panel = new PanelContainer { Name = "Panel", MouseFilter = Control.MouseFilterEnum.Stop };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = ThemePanelBg,
            BorderColor = new Color(accent, Entry.IsBetaVersion ? 0.90f : 0.78f),
            ShadowColor = new Color(accent.R, accent.G, accent.B, 0.22f),
            ShadowSize = (int)(14 * _scale),
        };
        box.BorderWidthTop = Math.Max(1, (int)(1.5f * _scale));
        box.BorderWidthRight = Math.Max(1, (int)(1.5f * _scale));
        box.BorderWidthBottom = Math.Max(1, (int)(1.5f * _scale));
        box.BorderWidthLeft = Math.Max(3, (int)(4 * _scale));
        box.SetCornerRadiusAll((int)(10 * _scale));
        box.SetContentMarginAll(12 * _scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer outer = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        outer.AddThemeConstantOverride("separation", 0);
        _panel.AddChild(outer);

        _headerBtnNormal = MakeBtnBox(new Color(accent, 0.10f), new Color(accent, 0.50f));
        _headerBtnActive = MakeBtnBox(new Color(accent, 0.28f), new Color(accent, 0.92f));

        // ---- Mini-Pill Bar (shown when Collapsed == true; still draggable, clickable to expand) ----
        _miniBar = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = Collapsed };
        _miniBar.AddThemeConstantOverride("separation", (int)(8 * _scale));
        outer.AddChild(_miniBar);

        MakeLabel(_miniBar, $"◈ v{Entry.Version}", 14, accent, bold: true);
        if (Entry.IsBetaVersion)
        {
            _miniBar.AddChild(CreateBetaBadge(_scale));
        }
        _miniWin = MakeLabel(_miniBar, "", 14, Muted, bold: true);
        _miniExpandBtn = MakeHeaderButton(_miniBar, "");
        _miniExpandBtn.Pressed += () => SetCollapsed(false, notify: true);
        _miniSettingsBtn = MakeHeaderButton(_miniBar, "⚙");
        _miniSettingsBtn.Pressed += () => OpenSettings?.Invoke();

        // ---- Full Expanded HUD ----
        _expandedRoot = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = !Collapsed };
        _expandedRoot.AddThemeConstantOverride("separation", (int)(4 * _scale));
        outer.AddChild(_expandedRoot);

        HBoxContainer head = Row(_expandedRoot, 6);
        _title = MakeLabel(head, "◈ SPIRE·NET", 17, accent, bold: true);
        _versionTag = MakeLabel(head, "v" + Entry.Version, 12, accentDim, bold: true);
        if (Entry.IsBetaVersion)
        {
            head.AddChild(CreateBetaBadge(_scale));
        }
        Control headSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddChild(headSpacer);

        _detailBtn = MakeHeaderButton(head, "");
        _detailBtn.Pressed += () =>
        {
            ToggleDetail();
            DetailToggled?.Invoke();
        };
        _collapseBtn = MakeHeaderButton(head, "");
        _collapseBtn.Pressed += () => SetCollapsed(true, notify: true);
        _settingsBtn = MakeHeaderButton(head, "⚙");
        _settingsBtn.Pressed += () => OpenSettings?.Invoke();

        // Dedicated full-width model row so trailing vXXXXXX step + protocol tag are never clipped.
        _model = MakeLabel(_expandedRoot, "", 12, Muted);
        _model.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _model.Visible = false;

        HFlowContainer metrics = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        metrics.AddThemeConstantOverride("h_separation", (int)(14 * _scale));
        metrics.AddThemeConstantOverride("v_separation", (int)(2 * _scale));
        _expandedRoot.AddChild(metrics);
        _win = MakeLabel(metrics, "", 18, Cream, bold: true);
        _value = MakeLabel(metrics, "", 15, Cyan);
        _hp = MakeLabel(metrics, "", 15, Cream);
        _floors = MakeLabel(metrics, "", 14, Muted);
        _latency = MakeLabel(metrics, "", 12, Muted);
        _confBadge = MakeLabel(metrics, "", 12, Gold, bold: true);
        _confBadge.Visible = false;

        // Live Value Trajectory Sparkline (plain Control + Draw signal — zero subclassing)
        HBoxContainer sparkRow = Row(_expandedRoot, 8);
        _sparkCanvas = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(360 * _scale, 26 * _scale),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _sparkCanvas.Draw += DrawSparkline;
        sparkRow.AddChild(_sparkCanvas);
        _sparkDelta = MakeLabel(sparkRow, "", 12, Good, bold: true);
        _sparkDelta.CustomMinimumSize = new Vector2(68 * _scale, 0);
        _sparkDelta.HorizontalAlignment = HorizontalAlignment.Right;

        // Compact Multiplayer Team Telemetry Strip
        _teamStrip = MakeLabel(_expandedRoot, "", 12, Cyan);
        _teamStrip.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _teamStrip.Visible = false;

        _context = MakeLabel(_expandedRoot, "", 14, accent);
        _context.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _warningPanel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _warningStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.28f, 0.14f, 0.04f, 0.88f),
            BorderColor = new Color(Mid, 0.92f),
        };
        _warningStyle.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
        _warningStyle.SetCornerRadiusAll(Math.Max(3, (int)(6 * _scale)));
        _warningStyle.ContentMarginLeft = 8 * _scale;
        _warningStyle.ContentMarginRight = 8 * _scale;
        _warningStyle.ContentMarginTop = 4 * _scale;
        _warningStyle.ContentMarginBottom = 4 * _scale;
        _warningPanel.AddThemeStyleboxOverride("panel", _warningStyle);
        _expandedRoot.AddChild(_warningPanel);
        _warning = MakeLabel(_warningPanel, "", 13, Mid, bold: true);
        _warning.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _status = MakeLabel(_expandedRoot, "", 14, Mid);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _status.Visible = false;

        _actionBar = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _actionBar.AddThemeConstantOverride("h_separation", (int)(8 * _scale));
        _actionBar.AddThemeConstantOverride("v_separation", (int)(4 * _scale));
        _expandedRoot.AddChild(_actionBar);
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            int slot = i;
            Button b = MakeHeaderButton(_actionBar, "");
            b.Visible = false;
            b.Pressed += () => _actionHandlers[slot]?.Invoke();
            _actionBtns[i] = b;
        }

        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        StyleBoxLine line = new StyleBoxLine { Color = new Color(accent, 0.35f), Thickness = Math.Max(1, (int)_scale) };
        sep.AddThemeStyleboxOverride("separator", line);
        _expandedRoot.AddChild(sep);

        _rowsScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseFilter = Control.MouseFilterEnum.Pass,
            Visible = false,
        };
        _expandedRoot.AddChild(_rowsScroll);

        _rows = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _rows.AddThemeConstantOverride("separation", (int)(2 * _scale));
        _rowsScroll.AddChild(_rows);
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes.Add(MakeRow(_rows));
        }

        _extraHeader = MakeLabel(_expandedRoot, "", 12, Muted);
        _extraHeader.Visible = false;
        _footer = MakeLabel(_expandedRoot, "", 12, Muted);
        _footer.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _footer.Visible = false;

        _panel.GuiInput += OnGuiInput;
        _layer.Visible = visible;

        Vector2 vp = GetViewportSize(parent);
        ApplyPanelMinWidth(vp);
        _panel.ResetSize();
        if (position.X < 0)
        {
            float baseW = Math.Min(560 * _scale, vp.X - 48f);
            position = new Vector2(Math.Max(12f, vp.X - baseW - 24f), position.Y);
        }
        position.X = Math.Clamp(position.X, 0, Math.Max(0, vp.X - 180 * _scale));
        position.Y = Math.Clamp(position.Y, 0, Math.Max(0, vp.Y - 80 * _scale));
        _panel.Position = position;
        SetKeysHint("F7", "F8", "F11");
        UpdateDetailButtonVisual();
        UpdateMiniWinLabel();
    }

    public static PanelContainer CreateBetaBadge(float scale)
    {
        PanelContainer pill = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
        };
        StyleBoxFlat sb = new StyleBoxFlat
        {
            BgColor = new Color(BetaAccent, 0.18f),
            BorderColor = new Color(BetaAccent, 0.90f),
        };
        sb.SetBorderWidthAll(Math.Max(1, (int)(1 * scale)));
        sb.SetCornerRadiusAll(Math.Max(4, (int)(8 * scale)));
        sb.ContentMarginLeft = 6 * scale;
        sb.ContentMarginRight = 6 * scale;
        sb.ContentMarginTop = 1 * scale;
        sb.ContentMarginBottom = 1 * scale;
        pill.AddThemeStyleboxOverride("panel", sb);

        Label lbl = new Label
        {
            Text = Entry.BetaBadgeText,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Font? font = BoldFont ?? BodyFont;
        if (font != null)
        {
            lbl.AddThemeFontOverride("font", font);
        }
        lbl.AddThemeFontSizeOverride("font_size", Math.Max(9, (int)(10 * scale)));
        lbl.AddThemeColorOverride("font_color", BetaAccent);
        pill.AddChild(lbl);
        return pill;
    }

    public Vector2 Position => _panel.Position;

    public void Dispose()
    {
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer.GetParent()?.RemoveChild(_layer);
            _layer.QueueFree();
        }
    }

    public void SetKeysHint(string detail, string toggle, string settings = "F11")
    {
        _detailKey = detail;
        _toggleKey = toggle;
        _settingsKey = settings;
        RefreshLanguage();
    }

    public void RefreshLanguage()
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _detailBtn.Text = zh ? "详情" : "Details";
        _detailBtn.TooltipText = zh ? $"切换详细数据 ({_detailKey})" : $"Toggle detailed metrics ({_detailKey})";
        _collapseBtn.Text = zh ? "收起" : "Fold";
        _collapseBtn.TooltipText = zh ? $"折叠为迷你悬浮条（按 {_toggleKey} 可完全隐藏）" : $"Collapse to mini pill (press {_toggleKey} to fully hide)";
        _settingsBtn.Text = "⚙";
        _settingsBtn.TooltipText = zh ? $"打开 SpireAdvisor 设置 ({_settingsKey})" : $"Open SpireAdvisor settings ({_settingsKey})";
        _miniExpandBtn.Text = zh ? "展开" : "Show";
        _miniExpandBtn.TooltipText = zh ? "展开 SpireAdvisor 面板" : "Expand SpireAdvisor overlay";
        _miniSettingsBtn.TooltipText = _settingsBtn.TooltipText;
        UpdateDetailButtonVisual();
        UpdateMiniWinLabel();
        ResetSize();
    }

    private void UpdateDetailButtonVisual()
    {
        _detailBtn.AddThemeStyleboxOverride("normal", Detailed ? _headerBtnActive : _headerBtnNormal);
        _detailBtn.AddThemeColorOverride("font_color", Detailed ? Cream : ThemeAccent);
    }

    private StyleBoxFlat MakeBtnBox(Color bg, Color border)
    {
        StyleBoxFlat sb = new StyleBoxFlat { BgColor = bg, BorderColor = border };
        sb.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
        sb.SetCornerRadiusAll(Math.Max(3, (int)(5 * _scale)));
        sb.ContentMarginLeft = 7 * _scale;
        sb.ContentMarginRight = 7 * _scale;
        sb.ContentMarginTop = 2 * _scale;
        sb.ContentMarginBottom = 2 * _scale;
        return sb;
    }

    private Button MakeHeaderButton(Control parent, string text)
    {
        Color accent = ThemeAccent;
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        Font? font = BodyFont;
        if (font != null)
        {
            b.AddThemeFontOverride("font", font);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(12 * _scale)));
        b.AddThemeColorOverride("font_color", accent);
        b.AddThemeColorOverride("font_hover_color", Cream);
        b.AddThemeColorOverride("font_pressed_color", Cream);

        b.AddThemeStyleboxOverride("normal", MakeBtnBox(new Color(accent, 0.10f), new Color(accent, 0.50f)));
        b.AddThemeStyleboxOverride("hover", MakeBtnBox(new Color(accent, 0.24f), new Color(accent, 0.90f)));
        b.AddThemeStyleboxOverride("pressed", MakeBtnBox(new Color(accent, 0.34f), accent));
        parent.AddChild(b);
        return b;
    }

    public void Toggle()
    {
        _layer.Visible = !_layer.Visible;
        if (!_layer.Visible)
        {
            _dragging = false;
        }
    }

    public void SetVisible(bool visible)
    {
        _layer.Visible = visible;
        if (!visible)
        {
            _dragging = false;
        }
    }

    public void SetCollapsed(bool collapsed, bool notify = false)
    {
        if (Collapsed == collapsed)
        {
            return;
        }
        Collapsed = collapsed;
        _expandedRoot.Visible = !collapsed;
        _miniBar.Visible = collapsed;
        ApplyPanelMinWidth(GetViewportSize(_panel));
        ResetSize();
        if (notify)
        {
            CollapsedChanged?.Invoke(collapsed);
        }
    }

    private static Vector2 GetViewportSize(Node node)
    {
        Vector2 vp = node.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            vp = new Vector2(1920, 1080);
        }
        return vp;
    }

    private void ApplyPanelMinWidth(Vector2 vp)
    {
        if (Collapsed)
        {
            _panel.CustomMinimumSize = Vector2.Zero;
            return;
        }
        float maxW = Math.Max(340f, vp.X - 24f);
        float targetW = Math.Min(520f * _scale, maxW);
        _panel.CustomMinimumSize = new Vector2(targetW, 0);
    }

    private void ResetSize()
    {
        Vector2 vp = GetViewportSize(_panel);
        ApplyPanelMinWidth(vp);
        if (!Collapsed)
        {
            if (_visibleRowCount > 0)
            {
                float measuredH = _rows.GetCombinedMinimumSize().Y;
                float wantH = (measuredH > 0 ? measuredH : _visibleRowCount * 28f * _scale) + 4f * _scale;
                float maxScrollH = Math.Max(140f, vp.Y * 0.48f);
                _rowsScroll.CustomMinimumSize = new Vector2(0, Math.Min(wantH, maxScrollH));
                _rowsScroll.Visible = true;
            }
            else
            {
                _rowsScroll.CustomMinimumSize = Vector2.Zero;
                _rowsScroll.Visible = false;
            }
        }
        _panel.ResetSize();
        Vector2 sz = _panel.Size;
        Vector2 p = _panel.Position;
        p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - sz.X));
        p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - sz.Y));
        _panel.Position = p;
    }

    public void ToggleDetail()
    {
        Detailed = !Detailed;
        UpdateDetailButtonVisual();
    }

    private HBoxContainer Row(Control parent, int sep)
    {
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(sep * _scale));
        parent.AddChild(h);
        return h;
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? BoldFont ?? BodyFont : BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(3 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private RowNodes MakeRow(Control parent)
    {
        RowNodes r = new RowNodes();
        r.Root = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        r.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0) };
        r.Style.SetCornerRadiusAll((int)(5 * _scale));
        r.Style.ContentMarginLeft = 6 * _scale;
        r.Style.ContentMarginRight = 6 * _scale;
        r.Style.ContentMarginTop = 1 * _scale;
        r.Style.ContentMarginBottom = 1 * _scale;
        r.Root.AddThemeStyleboxOverride("panel", r.Style);
        parent.AddChild(r.Root);
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(8 * _scale));
        r.Root.AddChild(h);
        r.Rank = MakeLabel(h, "", 14, ThemeAccentDim);
        r.Rank.CustomMinimumSize = new Vector2(22 * _scale, 0);
        r.Text = MakeLabel(h, "", 15, Cream);
        r.Text.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        r.Text.ClipText = true;
        r.Text.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        r.Text.CustomMinimumSize = new Vector2(150 * _scale, 0);
        Control bar = new Control { CustomMinimumSize = new Vector2(BarWidth * _scale, 10 * _scale), MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        ColorRect back = new ColorRect { Color = BarBack, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(BarWidth * _scale, 10 * _scale) };
        r.Fill = new ColorRect { Color = BarFill, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(0, 10 * _scale) };
        bar.AddChild(back);
        bar.AddChild(r.Fill);
        h.AddChild(bar);
        r.Pct = MakeLabel(h, "", 15, Cream);
        r.Pct.CustomMinimumSize = new Vector2(62 * _scale, 0);
        r.Pct.HorizontalAlignment = HorizontalAlignment.Right;
        r.Delta = MakeLabel(h, "", 12, Muted);
        r.Delta.CustomMinimumSize = new Vector2(52 * _scale, 0);
        r.Delta.HorizontalAlignment = HorizontalAlignment.Right;
        r.Root.Visible = false;
        return r;
    }

    private void OnGuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _dragging = true;
                _dragOffset = mb.GlobalPosition - _panel.Position;
            }
            else if (_dragging)
            {
                _dragging = false;
                Moved?.Invoke(_panel.Position);
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _dragging)
        {
            Vector2 vp = GetViewportSize(_panel);
            Vector2 p = mm.GlobalPosition - _dragOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _panel.Size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 40));
            _panel.Position = p;
            _panel.AcceptEvent();
        }
    }

    public void SetModel(string text, string? tooltip = null)
    {
        bool vis = !string.IsNullOrWhiteSpace(text);
        bool changed = _model.Visible != vis || _model.Text != text;
        _model.Visible = vis;
        _model.Text = text ?? "";
        _model.TooltipText = tooltip ?? text ?? "";
        if (changed)
        {
            ResetSize();
        }
    }

    public void SetWarning(string? text, bool severe = false)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        if (_warningPanel.Visible != vis || _warning.Text != t || _warningSevere != severe)
        {
            _warningPanel.Visible = vis;
            _warning.Text = t;
            _warningSevere = severe;
            Color accent = severe ? Bad : Mid;
            _warningStyle.BgColor = severe
                ? new Color(0.30f, 0.07f, 0.06f, 0.92f)
                : new Color(0.28f, 0.14f, 0.04f, 0.88f);
            _warningStyle.BorderColor = new Color(accent, 0.92f);
            _warning.AddThemeColorOverride("font_color", accent);
            ResetSize();
        }
    }

    public void SetStatus(string? text)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        if (_status.Visible != vis || _status.Text != t)
        {
            _status.Visible = vis;
            _status.Text = t;
            ResetSize();
        }
    }

    public void SetQuickActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        int count = actions == null ? 0 : Math.Min(actions.Count, _actionBtns.Length);
        string sig = count == 0 ? "" : string.Join("|", System.Linq.Enumerable.Take(System.Linq.Enumerable.Select(actions!, a => a.Label), count));
        if (sig == _actionSignature)
        {
            for (int i = 0; i < count; i++)
            {
                _actionHandlers[i] = actions![i].OnClick;
            }
            return;
        }
        _actionSignature = sig;
        _actionBar.Visible = count > 0;
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            if (i < count)
            {
                _actionBtns[i].Text = actions![i].Label;
                _actionBtns[i].Visible = true;
                _actionHandlers[i] = actions[i].OnClick;
            }
            else
            {
                _actionBtns[i].Visible = false;
                _actionHandlers[i] = null;
            }
        }
        ResetSize();
    }

    public void SetContext(string text)
    {
        if (_context.Text != text)
        {
            _context.Text = text;
            ResetSize();
        }
    }

    public void SetTeamStrip(string? text)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        if (_teamStrip.Visible != vis || _teamStrip.Text != t)
        {
            _teamStrip.Visible = vis;
            _teamStrip.Text = t;
            ResetSize();
        }
    }

    public void SetConfidence(double topProb, bool holdForAlly)
    {
        if (holdForAlly)
        {
            _confBadge.Text = "⏸ HOLD";
            _confBadge.AddThemeColorOverride("font_color", Magenta);
            _confBadge.Visible = true;
            return;
        }
        if (topProb <= 0)
        {
            _confBadge.Visible = false;
            return;
        }
        if (topProb >= 0.80)
        {
            _confBadge.Text = $"● LOCKED {topProb * 100:0}%";
            _confBadge.AddThemeColorOverride("font_color", Good);
        }
        else if (topProb >= 0.55)
        {
            _confBadge.Text = $"◐ CLEAR {topProb * 100:0}%";
            _confBadge.AddThemeColorOverride("font_color", Cyan);
        }
        else
        {
            _confBadge.Text = $"◈ FORK {topProb * 100:0}%";
            _confBadge.AddThemeColorOverride("font_color", Mid);
        }
        _confBadge.Visible = true;
    }

    public void ResetSparkline()
    {
        _vHistory.Clear();
        _sparkDelta.Text = "";
        _sparkCanvas.QueueRedraw();
    }

    private void DrawSparkline()
    {
        Vector2 sz = _sparkCanvas.Size;
        if (sz.X < 20 || sz.Y < 8) return;
        // Subtle dark telemetry well + baseline
        _sparkCanvas.DrawRect(new Rect2(Vector2.Zero, sz), new Color(0.01f, 0.025f, 0.05f, 0.72f), filled: true);
        _sparkCanvas.DrawRect(new Rect2(Vector2.Zero, sz), new Color(Cyan, 0.22f), filled: false, width: 1f);
        float midY = sz.Y * 0.5f;
        _sparkCanvas.DrawLine(new Vector2(2, midY), new Vector2(sz.X - 2, midY), new Color(Muted, 0.18f), 1f);
        int n = _vHistory.Count;
        if (n < 2) return;

        double vMin = _vHistory[0], vMax = _vHistory[0];
        for (int i = 1; i < n; i++)
        {
            if (_vHistory[i] < vMin) vMin = _vHistory[i];
            if (_vHistory[i] > vMax) vMax = _vHistory[i];
        }
        double pad = Math.Max(0.12, (vMax - vMin) * 0.18);
        vMin -= pad;
        vMax += pad;
        double span = Math.Max(1e-4, vMax - vMin);

        Vector2[] pts = new Vector2[n];
        Vector2[] poly = new Vector2[n + 2];
        float w = sz.X - 8f;
        float h = sz.Y - 6f;
        for (int i = 0; i < n; i++)
        {
            float x = 4f + (w * i) / (n - 1);
            float y = 3f + h * (float)(1.0 - (_vHistory[i] - vMin) / span);
            pts[i] = new Vector2(x, y);
            poly[i] = pts[i];
        }
        poly[n] = new Vector2(pts[n - 1].X, sz.Y - 2f);
        poly[n + 1] = new Vector2(pts[0].X, sz.Y - 2f);

        double delta = _vHistory[n - 1] - _vHistory[n - 2];
        Color lineCol = delta >= -0.02 ? Gold : Bad;
        _sparkCanvas.DrawColoredPolygon(poly, new Color(lineCol, 0.14f));
        _sparkCanvas.DrawPolyline(pts, new Color(lineCol, 0.95f), 2.0f * _scale, antialiased: true);
        Vector2 tip = pts[n - 1];
        _sparkCanvas.DrawCircle(tip, 4.5f * _scale, new Color(lineCol, 0.30f));
        _sparkCanvas.DrawCircle(tip, 2.3f * _scale, Cream);
    }

    public static Color WinColor(double p) => p >= 0.6 ? Good : p >= 0.3 ? Mid : Bad;

    private void UpdateMiniWinLabel()
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _miniWin.Text = _lastPwin.HasValue
            ? (zh ? "胜率 " : "Win ") + (_lastPwin.Value * 100).ToString("0.0") + "%"
            : (zh ? "胜率 —" : "Win —");
        _miniWin.AddThemeColorOverride("font_color", _lastPwin.HasValue ? WinColor(_lastPwin.Value) : Muted);
    }

    public void SetMetrics(double? pwin, double? value, double? hp, double? floors, double? ms)
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _lastPwin = pwin;
        _win.Text = pwin.HasValue ? (zh ? "胜率 " : "P(win) ") + (pwin.Value * 100).ToString("0.0") + "%" : (zh ? "胜率 —" : "P(win) —");
        _win.AddThemeColorOverride("font_color", pwin.HasValue ? WinColor(pwin.Value) : Muted);
        _value.Text = value.HasValue ? "V " + value.Value.ToString("0.000") : "";
        _hp.Visible = hp.HasValue;
        _hp.Text = hp.HasValue ? (zh ? "战后HP " : "HP after ") + (hp.Value * 100).ToString("0") + "%" : "";
        _floors.Text = floors.HasValue ? (zh ? "剩余 " : "floors ") + floors.Value.ToString("0.0") + (zh ? " 层" : "") : "";
        _latency.Text = ms.HasValue ? ms.Value.ToString("0") + " ms" : "";
        UpdateMiniWinLabel();
        if (value.HasValue)
        {
            if (_vHistory.Count == 0 || Math.Abs(_vHistory[_vHistory.Count - 1] - value.Value) > 1e-4)
            {
                _vHistory.Add(value.Value);
                if (_vHistory.Count > 44) _vHistory.RemoveAt(0);
            }
            if (_vHistory.Count >= 2)
            {
                double dv = _vHistory[_vHistory.Count - 1] - _vHistory[_vHistory.Count - 2];
                _sparkDelta.Text = (dv >= 0 ? "+" : "") + dv.ToString("0.00") + " V";
                _sparkDelta.AddThemeColorOverride("font_color", dv >= 0.01 ? Good : dv <= -0.02 ? Bad : Muted);
            }
            _sparkCanvas.QueueRedraw();
        }
    }

    /// <summary>The ranked rows, then the extra rows (end turn / potions outside the top N) under a small header.</summary>
    public void SetRows(IReadOnlyList<HudRow> rows, IReadOnlyList<HudRow> extra, string extraTitle, string footer)
    {
        int n = 0;
        for (int i = 0; i < rows.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], (i + 1).ToString(), rows[i]);
        }
        for (int i = 0; i < extra.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], "·", extra[i]);
        }
        for (int i = n; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _visibleRowCount = n;
        _extraHeader.Visible = false;
        _ = extraTitle;
        _footer.Visible = Detailed && footer.Length > 0;
        _footer.Text = footer;
        ResetSize();
    }

    private void Fill(RowNodes r, string rank, HudRow row)
    {
        Color accent = ThemeAccent;
        Color accentDim = ThemeAccentDim;
        r.Root.Visible = true;
        r.Rank.Text = row.Best ? "▶" : rank;
        r.Rank.AddThemeColorOverride("font_color", row.Best ? accent : accentDim);
        r.Text.Text = row.Text;
        r.Text.TooltipText = row.Text;
        r.Text.AddThemeColorOverride("font_color", (row.Banned || row.Pending) ? Muted : row.Best ? accent : Cream);
        r.Style.BgColor = row.Best ? new Color(accent, 0.16f) : new Color(Cyan, row.Pending ? 0f : (float)Math.Clamp(row.Prob * 0.09, 0, 0.07));
        float w = row.Pending ? 0f : (float)Math.Clamp(row.Prob, 0, 1) * BarWidth * _scale;
        r.Fill.Size = new Vector2(Math.Max(w, (!row.Pending && row.Prob > 0) ? 2 * _scale : 0), 10 * _scale);
        r.Fill.Color = row.Best ? (Entry.IsBetaVersion ? BarBestBeta : BarBest) : BarFill;
        r.Pct.Text = row.Pending ? "…" : row.Banned ? "—" : (row.Prob * 100).ToString(row.Prob >= 0.995 ? "0" : row.Prob >= 0.1 ? "0.0" : "0.00") + "%";
        r.Pct.AddThemeColorOverride("font_color", row.Pending ? Muted : row.Best ? accent : Cream);
        r.Delta.Visible = Detailed;
        r.Delta.Text = row.Pending ? "…" : row.Banned ? "ban" : "Δ" + row.DeltaLogit.ToString("0.00");
    }

    public void ClearRows()
    {
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _visibleRowCount = 0;
        _extraHeader.Visible = false;
        _footer.Visible = false;
        ResetSize();
    }
}
