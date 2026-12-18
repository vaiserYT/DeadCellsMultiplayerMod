using dc;
using DeadCellsMultiplayerMod.Ghost.Rendering;
using DeadCellsMultiplayerMod.Core.Models;
using dc.h2d;
using dc.hxd;
using dc.libs.heaps.slib;
using dc.pr;
using dc.shader;
using dc.ui;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Utilities;
using Serilog;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection.LightingInitializer;
using ModCore.Modules;
using DeadCellsMultiplayerMod.Tools;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.Connection
{
    /// <summary>
    /// Visual hub for the multiplayer menu. LobbySession keeps all networking/state logic; this
    /// view renders the pretty button screens (host/join LAN &amp; Steam, lobby status, errors).
    /// LobbySession feeds it through <see cref="BeginMenu"/>/<see cref="AddPendingButton"/>/
    /// <see cref="AddPendingInfo"/>/<see cref="CommitMenu"/>, and toggles the lobby display via
    /// <see cref="ShowLobbyMode"/>.
    /// </summary>
    public partial class ConnectionUI
    {
        private const int PanelInner = 0x101329, PanelInnerEdge = 0x404968, PanelInnerTop = 0x536384;
        private const int AccentColor = 0x66E7DA, Gold = 0xFFD484, Rose = 0xFF899F;
        private const int TextColor = 0xF5F3EC, HelpColor = 0xB4C4DD;
        private const int DisabledColor = 0x93A1BC, DisabledHelpColor = 0x93A1BC;
        private const int FieldFace = 0x0B1021, FieldBorder = 0x455779;
        private const double FieldCornerRadius = 4;

        internal enum UiMode
        {
            Lobby,
            Menu
        }

        internal sealed class PendingButton
        {
            public string Label = string.Empty;
            public string Help = string.Empty;
            public bool Enabled = true;
            public int Color = 0xFFFFFF;
            /// <summary>Rendered as an editable input field (bordered box), not a button plate.</summary>
            public bool FieldStyle;
            public Action? OnClick;
        }

        internal sealed class PendingInfo
        {
            public string Text = string.Empty;
            public int Color = 0xFFFFFF;
        }

        // ---------------------------------------------------------------- pending menu (fed by LobbySession)
        private static readonly List<PendingButton> PendingButtons = new();
        private static readonly List<PendingInfo> PendingInfos = new();

        // ---------------------------------------------------------------- instance state
        private Flow? rootFlow;
        private dc.h2d.Interactive? inter;
        private Flow? spritesflow;
        private readonly List<HSprite> sprites = new();
        private readonly List<GhostLabelState> connectionLabels = new();
        private readonly List<GhostLabelState> _fieldLabels = new();
        private readonly List<GhostLabelState> _codeLabels = new();
        private readonly List<GhostLabelState> _dialogLabels = new();

        private static void MenuLine(List<GhostLabelState> labels, dc.h2d.Object parent, string value,
            int color, double pixels, double x, double y, double w, double h, bool center = false)
        {
            if (string.IsNullOrWhiteSpace(value) || w <= 0 || h <= 0) return;
            int size = System.Math.Clamp((int)System.Math.Round(pixels), 13, 72);
            var name = NicknameFont.Create(parent, value, size, color, maxWidth: (int)(w * 1.6));
            labels.Add(name);
            PlaceName(name, x, y, w, h, center);
        }

        private static void RemoveNames(List<GhostLabelState> labels)
        {
            foreach (var name in labels) name.Remove();
            labels.Clear();
        }

        private static void PlaceName(GhostLabelState name, double x, double y, double w, double h, bool centered)
        {
            double width, height;
            if (name.Texture is { } tex)
            {
                width = tex.width;
                height = tex.height;
            }
            else if (name.Label is dc.ui.Text native)
            {
                width = native.textWidth;
                height = native.textHeight;
            }
            else return;
            var scale = System.Math.Min(1, System.Math.Min(w / System.Math.Max(1, width), h / System.Math.Max(1, height)));
            name.Label.scaleX = name.Label.scaleY = scale;
            name.Label.x = System.Math.Round(x + (centered ? (w - width * scale) / 2 : 0));
            name.Label.y = System.Math.Round(y + (h - height * scale) / 2);
            name.Label.posChanged = true;
        }
        private readonly List<string> lastConnections = new();
        private string lastLobbySlotsSignature = string.Empty;
        private Flow? lobbyCodeFlow;
        private dc.ui.Text? lobbyCodeTitleLabel;
        private dc.ui.Text? lobbyIdLabel;
        private string lastLobbyIdLabelText = string.Empty;
        /// <summary>Top-right styled lobby players card.</summary>
        private dc.h2d.Object? _lobbyPanelRoot;
        private double _lobbyPanelHeight;
        private UiMode _mode = UiMode.Lobby;
        private bool _keepLobbyVisible;
        private MenuPage _page;

        // menu list rendering (absolute layout inside the styled panel)
        private dc.h2d.Object? _menuRoot;
        /// <summary>Plates / content card — below hover and labels.</summary>
        private dc.h2d.Object? _menuChromeRoot;
        /// <summary>Hover rings — above plates, below labels so text never gets covered.</summary>
        private dc.h2d.Object? _menuHoverRoot;
        /// <summary>Button / field labels.</summary>
        private dc.h2d.Object? _menuLabelRoot;
        /// <summary>Hit targets on top.</summary>
        private dc.h2d.Object? _menuHitRoot;
        // Custom styled panel root (replaces UIBox for hub + other menus).
        private dc.h2d.Object? _panelRoot;
        private bool _menuVisible;
        private int _layoutW = 255;
        private int _layoutH = 720;
        private double _lastLayoutUiScale = double.NaN;
        private double _lastLayoutPixelScale = double.NaN;
        private int _layoutMetricProbeCountdown;
        private const int LayoutMetricProbeIntervalFrames = 10;
        private int _lobbyCodeProbeCountdown;
        private Graphics? _hoverBorder;
        /// <summary>Same callback as the screen's Back/Disconnect button; fired on Escape.</summary>
        private Action? _menuEscapeAction;

        // HashLink can retain a native Interactive after its screen has been removed.
        // Only capture an index and the binding table in native callbacks. Clearing
        // the table releases the screen and invalidates clicks from earlier layouts.
        private sealed class HitBindings
        {
            private readonly List<Action<Event>> _actions = new();
            private long _generation;

            public HlAction<Event> Bind(Action<Event> action)
            {
                var generation = _generation;
                var index = _actions.Count;
                _actions.Add(action);
                return new HlAction<Event>(e =>
                {
                    if (_generation == generation) _actions[index](e);
                });
            }

            public void Clear()
            {
                _generation++;
                _actions.Clear();
            }
        }

        private readonly HitBindings _menuHits = new(), _panelHits = new(), _promptHits = new();
        private static ConnectionUI? Instance;

        internal static object? LobbyTextMetrics() =>
            TryGetLiveInstance()?.connectionLabels.Select(name => name.TextMetrics()).ToArray();

        internal static object? MenuViewport() => TryGetLiveInstance() is { } ui
            ? new { width = ui._layoutW, height = ui._layoutH, originX = ui.root.absX, originY = ui.root.absY, page = ui._page.ToString() }
            : null;

        internal static object? TextMetrics()
        {
            var children = TryGetLiveInstance()?._menuLabelRoot?.children;
            if (children == null) return null;
            var result = new List<object?>();
            for (int i = 0; i < children.length; i++)
                if (children.getDyn(i) is dc.ui.Text label)
                    result.Add(TestHarness.LabelMetric(label));
            var ui = TryGetLiveInstance();
            if (ui != null)
            {
                result.AddRange(ui._fieldLabels.Select(name => name.TextMetrics()));
                if (ui._promptName != null) result.Add(ui._promptName.TextMetrics());
            }
            return result;
        }
        private HSprite? spriteui;
        private readonly LifecycleTracker _lifecycle = new("ConnectionUI");
        private readonly long _lifecycleGeneration;
        internal bool IsLiveMenu => _lifecycle.IsCurrent(_lifecycleGeneration);

        // A managed subclass of Process is rooted by HashLink even after disposal.
        // Attach only a display object to the native screen. Its callbacks below
        // are static, so a former screen never owns the managed menu.
        private readonly TitleScreen parent;
        internal readonly dc.h2d.Object root;

        private ConnectionUI(TitleScreen parent)
        {
            this.parent = parent;
            _lifecycleGeneration = _lifecycle.Start();
            Instance = this;
            root = new dc.h2d.Object(parent.root);
            MainPageLightingInitializer mainPage = new MainPageLightingInitializer(this);
            this.BuildUI();
            if (TestHarness.Enabled) TestHarness.TrackMenu(this);
            this.root.visible = set_visible;
        }

        public static bool set_visible
        {
            get
            {
                var instance = TryGetLiveInstance();
                return instance?.root?.visible ?? false;
            }
            set
            {
                var instance = TryGetLiveInstance();
                if (instance?.root == null)
                    return;

                try
                {
                    instance.root.visible = value;
                }
                catch
                {
                    // TitleScreen/Process teardown can invalidate root mid-return-to-menu.
                    Instance = null;
                }
            }
        }

        /// <summary>
        /// Returns the current ConnectionUI only while its Process root is still alive.
        /// </summary>
        private static ConnectionUI? TryGetLiveInstance()
        {
            var instance = Instance;
            if (instance == null)
                return null;

            try
            {
                if (!instance._lifecycle.IsCurrent(instance._lifecycleGeneration) ||
                    instance.root == null || instance.parent.destroyed)
                {
                    Instance = null;
                    return null;
                }
            }
            catch
            {
                Instance = null;
                return null;
            }

            return instance;
        }

        /// <summary>After gamepad connect/disconnect, window metrics can change; re-run layout.</summary>
        public static void RefreshLayoutAfterDisconnect()
        {
            try
            {
                var instance = TryGetLiveInstance();
                if (instance != null && set_visible)
                    instance.onResize();
            }
            catch
            {
            }
        }

        // ================================================================ menu screen API (called from LobbySession)

        /// <summary>Clears the pending screen, ensures the hub is visible and switches to menu mode.</summary>
        public static void BeginMenu()
        {
            PendingButtons.Clear();
            PendingInfos.Clear();
            _ConnectionUI.InvalidateLobbyPlayerSlots();
            var instance = TryGetLiveInstance();
            if (instance != null)
            {
                instance._mode = UiMode.Menu;
                instance._menuVisible = false;
            }
            set_visible = true;
        }

        /// <summary>Adds a pretty button to the pending screen.</summary>
        public static void AddPendingButton(string label, string help, bool enabled, int color, Action onClick, bool fieldStyle = false)
        {
            PendingButtons.Add(new PendingButton
            {
                Label = label ?? string.Empty,
                Help = help ?? string.Empty,
                Enabled = enabled,
                Color = color,
                FieldStyle = fieldStyle,
                OnClick = onClick
            });
        }

        /// <summary>Adds an informational line to the pending screen.</summary>
        public static void AddPendingInfo(string text, int color)
        {
            PendingInfos.Add(new PendingInfo
            {
                Text = text ?? string.Empty,
                Color = color
            });
        }

        /// <summary>
        /// Renders the accumulated pending screen. Call once at the end of a LobbySession Show* method.
        /// </summary>
        internal static void CommitMenu(MenuPage page)
        {
            var instance = TryGetLiveInstance();
            if (instance == null) return;
            instance._mode = UiMode.Menu;
            instance._keepLobbyVisible = page is MenuPage.Host or MenuPage.Client;
            instance._page = page;
            instance._menuVisible = true;
            instance.onResize();
        }

        public static void DismissAndHide()
        {
            var instance = TryGetLiveInstance();
            instance?.DismissMenuUi();
            set_visible = false;
        }

        /// <summary>Switches to the lobby display (player list + lobby code).</summary>
        public static void ShowLobbyMode()
        {
            var instance = TryGetLiveInstance();
            if (instance == null)
                return;
            _ConnectionUI.InvalidateLobbyPlayerSlots();
            instance._mode = UiMode.Lobby;
            instance._menuVisible = false;
            instance._keepLobbyVisible = false;
            instance._page = MenuPage.Notice;
            if (instance._menuRoot != null)
            {
                try { instance._menuRoot.visible = false; } catch { }
            }
            instance.onResize();
            instance.UpdateLobbyIdLabel(forceRefreshText: true);
        }

        // ================================================================ screen build

        private void BuildUI()
        {
            this.clean();

            this.rootFlow = new Flow(null);
            this.rootFlow.set_isVertical(true);
            this.rootFlow.set_verticalAlign(new FlowAlign.Middle());
            this.rootFlow.set_horizontalAlign(new FlowAlign.Right());

            this.root.addChild(this.rootFlow);
            this.onResize();
        }

        private static void SplitFieldCaption(PendingButton btn, out string caption, out string value)
        {
            string raw = btn.Label ?? string.Empty;
            int idx = raw.IndexOf(':');
            if (idx > 0)
            {
                caption = raw.Substring(0, idx).Trim();
                value = raw.Substring(idx + 1).Trim();
                if (string.IsNullOrEmpty(value))
                    value = "—";
                return;
            }

            caption = !string.IsNullOrWhiteSpace(btn.Help) ? btn.Help.Trim() : "Value";
            value = string.IsNullOrWhiteSpace(raw) ? "—" : raw.Trim();
        }

        private void ClearHoverBorder()
        {
            try { this._hoverBorder?.remove(); } catch { }
            this._hoverBorder = null;
        }

        private void DismissMenuUi()
        {
            _menuHits.Clear();
            _targets.Clear();
            _panelHits.Clear();
            this._menuVisible = false;
            this._page = MenuPage.Notice;
            this._mode = UiMode.Lobby;
            this._menuEscapeAction = null;
            ClearHoverBorder();
            CloseTextPrompt(apply: false);
            this.inter?.remove();
            this.inter = null;
            RemoveNames(_fieldLabels);
            try { this._menuRoot?.remove(); } catch { }
            this._menuRoot = null;
            this._menuChromeRoot = null;
            this._menuHoverRoot = null;
            this._menuLabelRoot = null;
            this._menuHitRoot = null;
            ClearLobbyPanel();
            try { this._panelRoot?.remove(); } catch { }
            this._panelRoot = null;
        }

        // ================================================================ lobby display

        private const double LobbyPanelBaseWidth = 440.0;

        private static double GetLobbyPanelWidth(double uiScale)
        {
            return LobbyPanelBaseWidth * uiScale;
        }

        private void EnsureLobbyPanel()
        {
            if (this._panelRoot == null)
                return;

            if (this._lobbyPanelRoot == null)
            {
                this._lobbyPanelRoot = new dc.h2d.Object(null);
                this._panelRoot.addChild(this._lobbyPanelRoot);
            }

            try { this._lobbyPanelRoot.set_visible(true); } catch { }
            RebuildLobbyPanelContent(_ConnectionUI.GetLobbyPlayerSlots());
        }

        private void HideLobbyPanel()
        {
            if (this._lobbyPanelRoot != null)
            {
                try { this._lobbyPanelRoot.set_visible(false); } catch { }
            }
            HideLobbyBeheadedSprites();
        }

        private void ClearLobbyPanel()
        {
            RemoveNames(_codeLabels);
            ClearLobbyBeheadedSprites();
            try { this._lobbyPanelRoot?.remove(); } catch { }
            this._lobbyPanelRoot = null;
            RemoveNames(connectionLabels);
            this.lastConnections.Clear();
            this.lastLobbySlotsSignature = string.Empty;
        }

        public void updateConnections()
        {
            RefreshConnections(null);
        }

        public static void NotifyConnectionsChanged()
        {
            _ConnectionUI.InvalidateLobbyPlayerSlots();
            TryGetLiveInstance()?.updateConnections();
        }

        private void RefreshConnections(List<string>? names)
        {
            if (!(this._mode == UiMode.Lobby || this._keepLobbyVisible))
                return;

            if (this._lobbyPanelRoot == null)
            {
                if (this._panelRoot == null)
                    return;
                EnsureLobbyPanel();
                return;
            }

            var slots = _ConnectionUI.GetLobbyPlayerSlots();
            if (!NeedsLobbySlotsRefresh(slots))
                return;
            RebuildLobbyPanelContent(slots);
        }

        private bool NeedsLobbySlotsRefresh(List<_ConnectionUI.LobbyPlayerSlot> slots)
        {
            var next = _ConnectionUI.BuildLobbySlotsSignature(slots);
            return !string.Equals(this.lastLobbySlotsSignature, next, StringComparison.Ordinal);
        }

        private void RebuildLobbyPanelContent(List<_ConnectionUI.LobbyPlayerSlot> slots)
        {
            if (this._lobbyPanelRoot == null || this._panelRoot == null)
                return;

            var uiScale = UiScale.GetResolutionScale();
            double panelW = GetLobbyPanelWidth(uiScale);
            double pad = 20.0 * uiScale;
            double screenPad = 28.0 * uiScale;

            string? lobbyCode = null;
            try
            {
                lobbyCode = LobbySession.GetSteamLobbyCodeForUi();
                if (string.IsNullOrWhiteSpace(lobbyCode))
                    lobbyCode = null;
                else
                    lobbyCode = lobbyCode.Trim().ToLowerInvariant();
            }
            catch
            {
                lobbyCode = null;
            }

            RemoveNames(_codeLabels);
            this._lobbyPanelRoot.removeChildren();
            RemoveNames(connectionLabels);

            // Beheaded row IS the players list — only keep a small card when a Steam lobby code is shown.
            if (lobbyCode != null)
            {
                double codeBlockH = 70.0 * uiScale;
                double panelH = pad + codeBlockH + pad;

                var chrome = new Graphics(this._lobbyPanelRoot);
                Frame(chrome, 0, 0, panelW, panelH, uiScale, AccentColor);
                MenuLine(_codeLabels, _lobbyPanelRoot, GetText.Instance.GetString("Lobby code") + T(" · Click to copy", " · Нажмите для копирования"), HelpColor,
                    20 * uiScale, pad, pad, panelW - 2 * pad, 26 * uiScale, true);
                MenuLine(_codeLabels, _lobbyPanelRoot, lobbyCode, AccentColor, 28 * uiScale,
                    pad, pad + 26 * uiScale, panelW - 2 * pad, 40 * uiScale, true);

                this.lastLobbyIdLabelText = lobbyCode;
                this._lobbyPanelHeight = panelH;
                this._lobbyPanelRoot.x = this._layoutW - panelW - screenPad;
                this._lobbyPanelRoot.y = screenPad;
                try { this._lobbyPanelRoot.set_visible(true); } catch { }
            }
            else
            {
                this.lastLobbyIdLabelText = string.Empty;
                this._lobbyPanelHeight = 0;
                this._lobbyPanelRoot.x = this._layoutW - panelW - screenPad;
                this._lobbyPanelRoot.y = screenPad;
                try { this._lobbyPanelRoot.set_visible(false); } catch { }
            }

            this.lastConnections.Clear();
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].Occupied)
                    this.lastConnections.Add(slots[i].Nick);
            }
            this.lastLobbySlotsSignature = _ConnectionUI.BuildLobbySlotsSignature(slots);

            PlaceLobbyBeheadedUnderPlayerList(slots, panelW, uiScale, screenPad);

            if (this.lobbyCodeFlow != null)
            {
                try { this.lobbyCodeFlow.set_visible(false); } catch { }
            }
        }

        private void ClearLobbyCodeUi()
        {
            this.lobbyCodeFlow?.remove();
            this.lobbyCodeFlow = null;

            this.lobbyCodeTitleLabel?.remove();
            this.lobbyCodeTitleLabel = null;
            this.lobbyIdLabel?.remove();
            this.lobbyIdLabel = null;
            this.lastLobbyIdLabelText = string.Empty;
        }

        private void UpdateLobbyIdLabel(bool forceRefreshText)
        {
            if (!(this._mode == UiMode.Lobby || this._keepLobbyVisible))
            {
                if (this.lobbyCodeFlow != null)
                {
                    try { this.lobbyCodeFlow.set_visible(false); } catch { }
                }
                return;
            }

            if (this._lobbyPanelRoot == null)
                return;

            if (!forceRefreshText)
            {
                if (this._lobbyCodeProbeCountdown > 0)
                {
                    this._lobbyCodeProbeCountdown--;
                    return;
                }

                this._lobbyCodeProbeCountdown = LayoutMetricProbeIntervalFrames;
            }

            string? lobbyCode = null;
            try
            {
                lobbyCode = LobbySession.GetSteamLobbyCodeForUi();
                if (string.IsNullOrWhiteSpace(lobbyCode))
                    lobbyCode = null;
                else
                    lobbyCode = lobbyCode.Trim().ToLowerInvariant();
            }
            catch
            {
                lobbyCode = null;
            }

            var next = lobbyCode ?? string.Empty;
            if (!forceRefreshText && string.Equals(this.lastLobbyIdLabelText, next, StringComparison.Ordinal))
                return;

            // Code appeared/changed — rebuild the card so the footer updates.
            RebuildLobbyPanelContent(_ConnectionUI.GetLobbyPlayerSlots());
        }

        // ================================================================ lifecycle

        private void clean()
        {
            _menuHits.Clear();
            _targets.Clear();
            _panelHits.Clear();
            _promptHits.Clear();
            if (ReferenceEquals(Instance, this))
            {
                PendingButtons.Clear();
                PendingInfos.Clear();
            }
            _menuEscapeAction = null;
            ClearLobbyCodeUi();
            ClearLobbyPanel();
            ClearHoverBorder();
            CloseTextPrompt(apply: false);
            RemoveNames(_fieldLabels);
            this._menuRoot?.remove();
            this._menuRoot = null;
            this._menuChromeRoot = null;
            this._menuHoverRoot = null;
            this._menuLabelRoot = null;
            this._menuHitRoot = null;
            this._panelRoot?.remove();
            this._panelRoot = null;
            this.rootFlow?.remove();
            this.inter?.remove();
            this.inter = null;
            this.sprites.Clear();
        }

        // Button column width inside the full-screen panel (non-hub menus).
        private const int SideContentWidth = 560;
        private void onResize()
        {
            if (this.rootFlow == null || this.root == null)
                return;

            var win = dc.hxd.Window.Class.getInstance();
            double screenWidth = UiScale.SceneSpan(win.get_width(), root.absX);
            double screenHeight = UiScale.SceneSpan(win.get_height(), root.absY);
            if (screenWidth <= 0 || screenHeight <= 0) return;

            ClearLobbyCodeUi();
            this.inter?.remove();
            this.inter = null;

            if (this.rootFlow != null)
            {
                try { this.rootFlow.visible = false; } catch { }
            }

            BuildFullScreenPanel(screenWidth, screenHeight);
            this._lastLayoutUiScale = UiScale.GetResolutionScale();
            this._lastLayoutPixelScale = UiScale.PixelScale;
            this._layoutMetricProbeCountdown = LayoutMetricProbeIntervalFrames;
            this._lobbyCodeProbeCountdown = LayoutMetricProbeIntervalFrames;

            bool showLobbyCard = this._mode == UiMode.Lobby || this._keepLobbyVisible;
            if (showLobbyCard && this._mode != UiMode.Menu)
                EnsureLobbyPanel();
            else
                HideLobbyPanel();

            if (this._mode == UiMode.Menu && this._menuVisible)
                RebuildMenuScreen();

            // Display-mode / resolution changes rebuild the panel on top of an open prompt.
            // Re-draw the prompt last so it stays above and matches the new size.
            if (this._promptOpen)
                RebuildTextPromptUi();
        }

        private void DrawStyledPanelFrame(dc.h2d.Object parent, double panelW, double panelH)
        {
            var g = new Graphics(parent);
            Rect(g, 0, 0, panelW, panelH, 0x080D22, .72);
            Rect(g, 0, 0, panelW, panelH * .13, 0x070B1A, .14);
            Rect(g, 0, panelH * .87, panelW, panelH * .13, 0x070B1A, .24);
        }

        /// <summary>Full-screen styled backdrop for every ConnectionUI menu.</summary>
        private void BuildFullScreenPanel(double screenWidth, double screenHeight)
        {
            this._panelRoot?.remove();
            this._panelRoot = new dc.h2d.Object(null);
            this.root.addChild(this._panelRoot);

            int panelW = System.Math.Max(1, (int)screenWidth);
            int panelH = System.Math.Max(1, (int)screenHeight);

            this._layoutW = panelW;
            this._layoutH = panelH;
            DrawStyledPanelFrame(this._panelRoot, panelW, panelH);

            // Full panel rebuild invalidates any previous lobby card reference.
            this._lobbyPanelRoot = null;

            this._panelRoot.x = 0;
            this._panelRoot.y = 0;
            this._panelRoot.set_visible(true);

            this.inter = new dc.h2d.Interactive(panelW, panelH, this._panelRoot, null);
            _panelHits.Clear();
            this.inter.onClick = _panelHits.Bind(this.OnClick);
        }

        private void BGtext()
        {
            // Legacy entry point — lobby chrome now lives in EnsureLobbyPanel / RebuildLobbyPanelContent.
            EnsureLobbyPanel();
        }

        private void update()
        {
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var perfStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;

            // Some display-mode changes do not dispatch Process.onResize. Detect them from the
            // live window and rebuild after the game has applied the new metrics, otherwise text
            // keeps the old bitmap scale/positions while the panel has already moved.
            if (this._layoutMetricProbeCountdown > 0)
            {
                this._layoutMetricProbeCountdown--;
            }
            else
            {
                this._layoutMetricProbeCountdown = LayoutMetricProbeIntervalFrames;
                try
                {
                    var win = dc.hxd.Window.Class.getInstance();
                    var liveUiScale = UiScale.GetResolutionScale();
                    var livePixelScale = UiScale.PixelScale;
                    if (win != null &&
                        (UiScale.SceneSpan(win.get_width(), root.absX) != this._layoutW ||
                         UiScale.SceneSpan(win.get_height(), root.absY) != this._layoutH ||
                         double.IsNaN(this._lastLayoutUiScale) ||
                         System.Math.Abs(liveUiScale - this._lastLayoutUiScale) > 0.001 ||
                         System.Math.Abs(livePixelScale - this._lastLayoutPixelScale) > 0.001))
                    {
                        this.onResize();
                    }
                }
                catch
                {
                }
            }

            bool promptWasOpen = this._promptOpen;
            TickTextPrompt();
            if (_menuVisible && set_visible && LobbySession.TickBindingCapture()) return;
            TickNavigation(promptWasOpen);
            TickMenuEscape(promptWasOpen);

            if (_lobbyBeheadedRoot?.visible == true)
                LobbyHeadFx.TickAll(System.Math.Min(3.0, GetLobbyAnimDt()) / 60.0);

            if (this._mode != UiMode.Menu || this._keepLobbyVisible)
            {
                var slots = _ConnectionUI.GetLobbyPlayerSlots();
                if (NeedsLobbySlotsRefresh(slots))
                    RebuildLobbyPanelContent(slots);
                else
                    UpdateLobbyIdLabel(forceRefreshText: false);

                FlushPendingLobbyBeheadedSkinApply();
            }
            else if (this._menuVisible)
            {
                UpdateLobbyIdLabel(forceRefreshText: false);
            }

            // After skin rebind: step idle, then place heads on this frame's headBone.
            try { TickLobbyHeadBones(); } catch { }

            if (perfEnabled)
            {
                var elapsedMs = RuntimeHitchWatch.GetElapsedMilliseconds(perfStart);
                if (elapsedMs >= RuntimeHitchWatch.ModFrameSlowThresholdMs)
                    RuntimeHitchWatch.LogSlow(Log.Logger, "ConnectionUI.Update", elapsedMs);
            }
        }

        private void onDispose()
        {
            if (!_lifecycle.TryBeginStop()) return;

            try
            {
                clean();
            }
            catch
            {
            }
            finally
            {
                _lifecycle.MarkDisposed();
                if (ReferenceEquals(Instance, this))
                    Instance = null;
                try { root.remove(); } catch { }
            }
        }

        private void postUpdate()
        {
            // Title-screen processes can overwrite DirLighted globals after our update().
            // Push them again so ColorMap stays in the linked shader while the lobby is up.
            if (this._lobbyBeheadedRoot != null)
                PushLobbyBeheadedLighting();
        }

        /// <summary>Escape = same as Back/Disconnect, unless the text prompt consumed Escape this frame.</summary>
        private void TickMenuEscape(bool promptWasOpen)
        {
            if (promptWasOpen || this._promptOpen || Environment.TickCount64 < _allowKeysAt)
                return;
            // Host/client lobby (session already created): never treat Escape as Back/Disconnect.
            if (this._keepLobbyVisible)
                return;
            if (!this._menuVisible || this._menuEscapeAction == null)
                return;
            if (!set_visible)
                return;

            try
            {
                if (!Key.Class.isPressed(27))
                    return;
                var cb = this._menuEscapeAction;
                try { cb(); }
                catch (Exception ex) { Log.Debug("[ConnectionUI] Escape back failed: {Message}", ex.Message); }
            }
            catch
            {
            }
        }

        private void OnClick(Event e)
        {
            // Buttons own their hit events. Replaying the same click against a rebuilt
            // panel can otherwise activate Back on the newly opened lobby.
            // Lobby card click → copy Steam lobby code when present.
            if (this._lobbyPanelRoot == null || !this._lobbyPanelRoot.visible)
                return;
            if (string.IsNullOrEmpty(this.lastLobbyIdLabelText))
                return;

            var relX = e.relX;
            var relY = e.relY;
            double cardX = this._lobbyPanelRoot.x;
            double cardY = this._lobbyPanelRoot.y;
            double cardW = GetLobbyPanelWidth(UiScale.GetResolutionScale());
            double cardH = this._lobbyPanelHeight > 1.0
                ? this._lobbyPanelHeight
                : 420.0 * UiScale.GetResolutionScale();
            if (relX < cardX || relX > cardX + cardW || relY < cardY || relY > cardY + cardH)
                return;

            if (LobbySession.TryCopySteamLobbyCodeFromUi())
                MultiplayerUI.PushSystemMessage("Lobby id copied to clipboard");
        }

        private static ConnectionUI? ForScreen(TitleScreen screen)
        {
            var ui = Instance;
            if (ui == null || !ui.IsLiveMenu) return null;
            return ReferenceEquals(ui.parent, screen) ||
                (screen.HashlinkPointer != 0 && screen.HashlinkPointer == ui.parent.HashlinkPointer)
                ? ui : null;
        }

        public static void Initialize(ModEntry entry)
        {
            Hook_TitleScreen.update += static (orig, screen) =>
            {
                orig(screen);
                ForScreen(screen)?.update();
            };
            Hook_TitleScreen.postUpdate += static (orig, screen) =>
            {
                orig(screen);
                ForScreen(screen)?.postUpdate();
            };
            Hook_TitleScreen.onResize += static (orig, screen) =>
            {
                orig(screen);
                ForScreen(screen)?.onResize();
            };
            Hook_TitleScreen.onDispose += static (orig, screen) =>
            {
                try { ForScreen(screen)?.onDispose(); }
                finally { orig(screen); }
            };
            entry.Logger.Information("\x1b[32m[[ModEntry.ConnectionUI] Initializing ConnectionUI...]\x1b[0m ");
        }

        /// <summary>
        /// Ensures ConnectionUI exists on the given TitleScreen. Called from mainMenu hook.
        /// </summary>
        public static void EnsureCreated(TitleScreen screen)
        {
            if (ForScreen(screen) != null) return;
            Instance?.onDispose();
            var connectionUI = new ConnectionUI(screen);
            try
            {
                connectionUI.root?.set_visible(false);
            }
            catch
            {
            }
        }
    }
}
