// The app's windows: main window, settings, app picker, a small text prompt, and the on-screen switch message.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TVMode
{
    // ------------------------------------------------------------------ Main window
    class MainForm : ThemedForm
    {
        const int HOTKEY_TOGGLE = 1;
        const float W = 640;
        const float WindowPadding = 16, CardGap = 12;

        bool allowShow, exiting, trayHintShown, hotkeyRegistered;
        Mode currentMode = Mode.Unknown;

        // controls (recreated on every BuildUi)
        Pill pill;
        FlatButton btnPc, btnTv;
        ProfileUi pcUi, tvUi;
        Card setupCard;
        Label setupHeading, setupDetail;
        Card appCard;
        Card appRows;
        FlatButton addAppButton;
        int appCardVisibleRows;
        StatusToast statusToast;
        string statusText = "";
        bool statusError;

        NotifyIcon tray;
        ContextMenuStrip trayMenu;
        ToolStripMenuItem trayPc, trayTv;
        Icon appIcon, trayIcon;
        System.Windows.Forms.Timer refreshTimer, displayChangeTimer, statusTimer;
        SettingsDialog settingsDialog;
        bool setupOpen;
        Thread appWorker;
        volatile int switchVersion;

        class ProfileUi
        {
            public Mode Mode;
            public Card Box;
            public CheckList Screens;
            public Label Layout, Sound;
            public FlatButton Save, LayoutMenu;
            public ToolTip LayoutTip;
            public SoundPicker Audio;
        }

        /// <summary>A switch to run as soon as the app is up (it was started by a desktop shortcut), or null.</summary>
        string startCommand;

        public MainForm(bool startHidden, string startCommand = null) : base(Native.PrimaryDpi())
        {
            this.startCommand = startCommand;
            allowShow = !startHidden;
            Text = Program.AppName;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            appIcon = LoadAppIcon(0);
            trayIcon = LoadAppIcon(SystemInformation.SmallIconSize.Width);
            Icon = appIcon;

            BuildTray();

            refreshTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            refreshTimer.Tick += delegate { refreshTimer.Stop(); RefreshAll(); };
            // Plugging in or turning on a screen: refresh the lists once things settle.
            displayChangeTimer = new System.Windows.Forms.Timer { Interval = 1200 };
            displayChangeTimer.Tick += delegate { displayChangeTimer.Stop(); RefreshAll(); };
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            statusTimer = new System.Windows.Forms.Timer { Interval = 6000 };
            statusTimer.Tick += delegate { DismissStatus(); };

            // Keep the "Start with Windows" entry pointing at this exe if it was moved.
            try { if (Settings.StartWithWindows) Settings.StartWithWindows = true; } catch { }

            BuildUi();
        }

        static Icon LoadAppIcon(int size)
        {
            try
            {
                using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("TVMode.app.ico"))
                    if (s != null) return size > 0 ? new Icon(s, size, size) : new Icon(s);
            }
            catch { }
            return SystemIcons.Application;
        }

        // ---------------- layout

        protected override void BuildUi()
        {
            ClearUi();
            appCard = null;

            // Header
            AddLabel(this, Program.AppName, WindowPadding, 16, 184, 32, Sc.Title(), Theme.Fg, ContentAlignment.MiddleLeft);
            pill = Place(this, new Pill { Font = Sc.Small(true), Visible = false }, 200 + CardGap, 20, 100, 24);
            var btnSettings = IconButton(Theme.GlyphSettings, "Settings", W - WindowPadding - 32);
            btnSettings.Click += delegate { OpenSettings(); };
            var btnRefresh = IconButton(Theme.GlyphRefresh, "Refresh", W - WindowPadding - 32 - 40);
            btnRefresh.Click += delegate { RefreshAll(); SetStatus("Refreshed.", false); };

            // Mode buttons
            float colW = (W - 2 * WindowPadding - CardGap) / 2;
            btnPc = ModeButton("PC mode", Theme.GlyphPc, WindowPadding, colW);
            btnTv = ModeButton("TV mode", Theme.GlyphTv, WindowPadding + colW + CardGap, colW);
            btnPc.Click += delegate { DoSwitch(Mode.PC); };
            btnTv.Click += delegate { DoSwitch(Mode.TV); };

            // Profiles
            pcUi = BuildProfile(Mode.PC, "PC profile", WindowPadding, colW);
            tvUi = BuildProfile(Mode.TV, "TV profile", WindowPadding + colW + CardGap, colW);
            BuildSetupCard();

            statusToast = new StatusToast(Sc);
            statusToast.Dismissed += delegate { DismissStatus(); };
            Controls.Add(statusToast);

            RefreshAll();
            ActiveControl = btnPc;
        }

        FlatButton IconButton(string glyph, string tip, float x)
        {
            var b = Place(this, new FlatButton { Style = FlatButton.Kind.Icon, Glyph = glyph, GlyphFont = Sc.Icons(16), Text = tip, AccessibleName = tip }, x, 16, 32, 32);
            new ToolTip().SetToolTip(b, tip);
            return b;
        }

        FlatButton ModeButton(string title, string glyph, float x, float w)
        {
            return Place(this, new FlatButton
            {
                Style = FlatButton.Kind.Mode, Text = title, Font = Sc.Body(true), Glyph = glyph, GlyphFont = Sc.Icons(24),
                SubtitleFont = Sc.Small(), Radius = 12
            }, x, 64, w, 64);
        }

        ProfileUi BuildProfile(Mode mode, string title, float x, float w)
        {
            var ui = new ProfileUi { Mode = mode };
            ui.Box = Place(this, new Card { Radius = 12 * Sc.F, AccessibleName = title, AccessibleRole = AccessibleRole.Grouping },
                x, 128 + CardGap, w, 208);
            float iw = w - 32;

            AddLabel(ui.Box, title, 16, 16, iw, 24, Sc.Body(true), Theme.Fg, ContentAlignment.MiddleLeft);

            Caption(ui.Box, "Screens to turn on", 16, 48, iw);
            ui.Screens = Place(ui.Box, new CheckList
            {
                Font = Sc.Body(), DetailFont = Sc.Small(true), GlyphFont = Sc.Icons(16), RowHeight = Sc.S(32),
                AccessibleName = title + " screens"
            }, 16, 64, iw, 32);
            ui.Screens.RowToggled += delegate { SaveScreens(ui); };

            ui.Layout = AddLabel(ui.Box, "", 16, 0, iw - 96, 32, Sc.Body(), Theme.Fg, ContentAlignment.MiddleLeft);
            ui.Save = Place(ui.Box, new FlatButton { Text = "Save", Font = Sc.Body(true), AccessibleName = "Save " + title + " layout" },
                w - 16 - 88, 0, 48, 32);
            ui.Save.Click += delegate { SaveCurrentLayout(ui); };
            ui.LayoutMenu = Place(ui.Box, new FlatButton { Style = FlatButton.Kind.Icon, Glyph = "\uE712", GlyphFont = Sc.Icons(16),
                AccessibleName = title + " layout options" }, w - 16 - 32, 0, 32, 32);
            ui.LayoutMenu.Click += delegate { ShowLayoutMenu(ui); };
            ui.LayoutTip = new ToolTip();
            ui.Box.Disposed += delegate { ui.LayoutTip.Dispose(); };
            ui.LayoutTip.SetToolTip(ui.Save, "Save the screens and layout you are using now");
            ui.LayoutTip.SetToolTip(ui.LayoutMenu, "Layout options");

            ui.Sound = Caption(ui.Box, "Sound", 16, 0, iw);
            ui.Audio = Place(ui.Box, new SoundPicker(Sc, title + " sound output"), 16, 0, iw, 32);
            ui.Audio.SelectionChanged += delegate { OnAudioChanged(ui); };
            return ui;
        }

        void LayoutProfile(ProfileUi ui)
        {
            ui.Screens.Height = Math.Max(1, Math.Min(4, ui.Screens.Rows.Count)) * ui.Screens.RowHeight;
            int bottom = ui.Screens.Bottom;
            ui.Layout.Top = ui.Save.Top = ui.LayoutMenu.Top = bottom + Sc.S(8);
            ui.Sound.Top = bottom + Sc.S(48);
            ui.Audio.Top = bottom + Sc.S(64);
            ui.Box.Height = ui.Audio.Bottom + Sc.S(16);
        }

        void BuildSetupCard()
        {
            float width = W - 2 * WindowPadding;
            setupCard = Place(this, new Card { Radius = Sc.S(12), Visible = false, AccessibleRole = AccessibleRole.Grouping },
                WindowPadding, 0, width, 48);
            setupHeading = AddLabel(setupCard, "", 16, 8, width - 200, 16, Sc.Body(true), Theme.Fg);
            setupDetail = AddLabel(setupCard, "", 16, 24, width - 200, 16, Sc.Small(), Theme.Muted);
            var run = Place(setupCard, new FlatButton { Text = "Run setup wizard", Style = FlatButton.Kind.Primary, Font = Sc.Body(true) },
                width - 16 - 152, 8, 152, 32);
            run.Click += delegate { OpenSetup(); };
        }

        void UpdateSetupCard(List<DisplayTarget> displays)
        {
            var screens = Settings.Tv.Screens;
            bool empty = screens.Count == 0;
            // Prefer the HDMI screens if the TV profile also contains a desk display.
            var hdmi = screens.Where(s => ScreenConnection(s.Name) == "HDMI").ToList();
            var external = screens.Where(s => ScreenConnection(s.Name) != "Built-in" && ScreenConnection(s.Name) != "LVDS").ToList();
            var targets = hdmi.Count > 0 ? hdmi : external.Count > 0 ? external : screens;
            bool disconnected = !empty && displays != null && !targets.Any(s => displays.Any(d => d.Key == s.Key));
            setupHeading.Text = empty ? "TV profile is empty" : disconnected ? "TV not connected" : "";
            setupDetail.Text = empty ? "Choose the screens and sound for TV mode."
                : disconnected ? "Turn on or connect your TV, then run setup." : "";
            setupCard.AccessibleName = setupHeading.Text;
            setupCard.Visible = setupHeading.Text.Length > 0;
        }

        void LayoutMain()
        {
            LayoutProfile(pcUi);
            LayoutProfile(tvUi);

            int appsTop = Math.Max(pcUi.Box.Bottom, tvUi.Box.Bottom) + Sc.S(CardGap);
            setupCard.Top = appsTop;
            if (setupHeading.Text.Length > 0) appsTop = setupCard.Bottom + Sc.S(CardGap);
            int appCount = Settings.TvApps.Count;
            float headH = appCount > 0 ? 72 : 48;
            float footH = appCount > 0 ? 12 : 8;
            var workArea = (IsHandleCreated ? Screen.FromHandle(Handle) : Screen.PrimaryScreen).WorkingArea;
            float room = (workArea.Height - (Height - ClientSize.Height) - appsTop) / Sc.F - headH - footH - WindowPadding;
            int visible = Math.Max(1, Math.Min(Math.Min(appCount, MaxVisibleApps), (int)(room / AppRowH)));
            bool rebuildAppCard = appCard == null || appCardVisibleRows != visible;
            bool restoreAppFocus = rebuildAppCard && appCard != null && appCard.ContainsFocus;
            int focusedApp = -1;
            string focusedAction = null;
            if (rebuildAppCard)
            {
                if (appCard != null)
                {
                    if (restoreAppFocus)
                    {
                        var row = appRows.Controls.Cast<Control>().FirstOrDefault(c => c.ContainsFocus);
                        if (row != null)
                        {
                            focusedApp = appRows.Controls.IndexOf(row);
                            var action = row.Controls.Cast<Control>().FirstOrDefault(c => c.Focused);
                            if (action != null) focusedAction = action.Name;
                        }
                    }
                    appCard.Dispose();
                }
                float rowsHeight = appCount > 0 ? visible * AppRowH : 24;
                appCard = BuildAppCard(WindowPadding, W - 2 * WindowPadding, headH, rowsHeight, footH, visible);
                appCardVisibleRows = visible;
            }
            appCard.Top = appsTop;
            ClientSize = new Size(Sc.S(W), appCard.Bottom + Sc.S(WindowPadding));
            statusToast.Present(statusText, statusError, ClientSize);
            if (restoreAppFocus) FocusAppAction(focusedApp, focusedAction);
            KeepOnScreen();
        }

        const int MaxVisibleApps = 3;
        const float AppRowH = 48;

        // Two switch columns on every app row, under headings at the top of the list.
        const float SwitchColW = 108, RowButtonW = 24;

        /// <summary>X (in row coordinates) where a switch column starts: 0 = "Open in TV mode", 1 = "Close in PC mode".</summary>
        static float SwitchColX(float rowWidth, int column)
        {
            float buttons = RowButtonW * 2 + 8;
            return rowWidth - 12 - buttons - 8 - SwitchColW * (2 - column);
        }

        /// <summary>"Apps for TV mode": one row per app with two labeled switches.</summary>
        Card BuildAppCard(float x, float w, float headH, float rowsHeight, float footH, int visible)
        {
            var apps = Settings.TvApps;
            var card = Place(this, new Card { Radius = 12 * Sc.F, AccessibleName = "Apps for TV mode", AccessibleRole = AccessibleRole.Grouping },
                x, 0, w, headH + rowsHeight + footH);
            float iw = w - 32;

            AddLabel(card, "Apps for TV mode", 16, 16, iw - 140, 24, Sc.Body(true), Theme.Fg);
            addAppButton = Place(card, new FlatButton { Text = "Add app", Glyph = "", GlyphFont = Sc.Icons(12), Font = Sc.Body(true) },
                w - 16 - 116, 12, 116, 32);
            addAppButton.Click += (sender, e) => ShowAddMenu((Control)sender);

            bool scroll = apps.Count > visible;
            var rows = Place(card, new Card { Fill = Theme.Card, Border = Theme.Card, BackColor = Theme.Card, Radius = 0, AutoScroll = scroll },
                8, headH, w - 16, rowsHeight);
            appRows = rows;
            if (scroll) Native.ApplyScrollbarTheme(rows);

            if (apps.Count == 0)
            {
                AddLabel(rows, "No apps yet. Add one, like Steam Big Picture or a media player.", 8, 0, w - 32, rowsHeight,
                    Sc.Body(), Theme.Muted, ContentAlignment.MiddleLeft);
            }
            float rowW = w - 16 - (scroll ? SystemInformation.VerticalScrollBarWidth / Sc.F : 0);
            for (int i = 0; i < apps.Count; i++) BuildAppRow(rows, apps[i], i * AppRowH, rowW);

            if (apps.Count > 0)
            {
                // Column headings, lined up over the switches (rows sit 8 + 8 px in from the card edge).
                float rw = rowW - 16, offset = 16;
                var headFont = Sc.Small(true);
                AddLabel(card, "APP", offset + 12, 48, 120, 16, headFont, Theme.Muted);
                AddLabel(card, "OPEN IN TV MODE", offset + SwitchColX(rw, 0), 48, SwitchColW, 16, headFont, Theme.Muted, ContentAlignment.TopCenter);
                AddLabel(card, "CLOSE IN PC MODE", offset + SwitchColX(rw, 1), 48, SwitchColW, 16, headFont, Theme.Muted, ContentAlignment.TopCenter);
            }
            return card;
        }

        void BuildAppRow(Card rows, TvApp app, float top, float w)
        {
            string name = AppLauncher.NameOf(app);
            float rw = w - 16;
            var row = Place(rows, new Card { Fill = Theme.Inset, BackColor = Theme.Card, Radius = 8 * Sc.F,
                AccessibleName = name, AccessibleRole = AccessibleRole.Grouping }, 8, top + 4, rw, AppRowH - 8);

            const float textX = 48, btnW = RowButtonW, switchW = 44;
            var icon = AppCatalog.IconFor(app.Path, Sc.S(24));
            var pic = Place(row, new PictureBox { Image = icon, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Theme.Inset }, 12, 8, 24, 24);
            row.Disposed += delegate { if (icon != null) icon.Dispose(); };

            bool canClose = AppLauncher.CanClose(app.Path);
            float textW = SwitchColX(rw, 0) - textX - 8;
            var title = AddLabel(row, name, textX, 2, textW, 20, Sc.Body(true), Theme.Fg);
            var summary = AddLabel(row, "", textX, 21, textW, 18, Sc.Small(), Theme.Muted);

            // Column 1: does this app open automatically in TV mode? (It stays in the list either way.)
            var open = Place(row, new Toggle { Name = "openApp", Surface = Theme.Inset, AccessibleName = "Open " + name + " in TV mode" },
                SwitchColX(rw, 0) + (SwitchColW - switchW) / 2, 8, switchW, 24);
            open.SetQuietly(app.OpenInTv);
            new ToolTip().SetToolTip(open, "On: " + name + " opens automatically when you switch to TV mode.\nOff: it stays in the list but doesn't open.");

            // Column 2: close it again when going back to PC mode?
            var close = Place(row, new Toggle { Name = "closeApp", Surface = Theme.Inset, AccessibleName = "Close " + name + " in PC mode" },
                SwitchColX(rw, 1) + (SwitchColW - switchW) / 2, 8, switchW, 24);
            close.SetQuietly(canClose && app.CloseOnPc);
            var closeTip = new ToolTip();

            Image faded = null;
            row.Disposed += delegate { if (faded != null) faded.Dispose(); };
            Action showState = delegate
            {
                title.ForeColor = app.OpenInTv ? Theme.Fg : Theme.Muted;
                summary.Text = Summary(app, canClose);
                summary.ForeColor = app.OpenInTv ? Theme.Muted : Theme.Faint;
                if (icon != null && !app.OpenInTv && faded == null) faded = Faded(icon);
                pic.Image = app.OpenInTv ? icon : faded;

                // Closing only matters for an app that opens, and only some apps can be closed.
                close.Enabled = canClose && app.OpenInTv;
                closeTip.SetToolTip(close,
                    !canClose ? "Store apps and web links can't be closed automatically - close it yourself."
                    : !app.OpenInTv ? "Turn on \"Open in TV mode\" first."
                    : AppLauncher.IsSteam(app.Path) ? "On: leaves Big Picture when you go back to PC mode (and quits Steam if TV mode started it).\nOff: Big Picture stays open."
                    : "On: closes " + name + " when you go back to PC mode (only the copy TV mode opened).\nOff: it stays open.");
            };
            showState();

            open.CheckedChanged += delegate
            {
                app.OpenInTv = open.Checked;
                SaveQuietly();
                showState();
                SetStatus(app.OpenInTv ? name + " will open in TV mode." : name + " won't open in TV mode. It stays in the list - switch it back on any time.", false);
            };
            close.CheckedChanged += delegate
            {
                app.CloseOnPc = close.Checked;
                SaveQuietly();
                showState();
                SetStatus(close.Checked ? name + " will close when you go back to PC mode." : name + " will stay open in PC mode.", false);
            };

            var options = Place(row, new FlatButton { Name = "appOptions", Style = FlatButton.Kind.Icon, Glyph = "", GlyphFont = Sc.Icons(13),
                Text = "Start options", AccessibleName = "Start options for " + name },
                rw - 12 - btnW * 2 - 8, 8, btnW, 24);
            options.Click += delegate { EditAppOptions(app); };
            new ToolTip().SetToolTip(options, string.IsNullOrEmpty(app.Args) ? "Start options" : "Start options: " + app.Args);

            var remove = Place(row, new FlatButton { Name = "removeApp", Style = FlatButton.Kind.Icon, Glyph = "", GlyphFont = Sc.Icons(12),
                Text = "Remove " + name },
                rw - 12 - btnW, 8, btnW, 24);
            remove.Click += delegate { BeginInvoke((MethodInvoker)delegate { RemoveApp(app); }); };
            new ToolTip().SetToolTip(remove, "Remove from the list");

            foreach (var action in new Control[] { open, close, options, remove })
                action.Enter += delegate { rows.ScrollControlIntoView(row); };
        }

        /// <summary>Grey, see-through copy of an icon, for apps that are switched off.</summary>
        static Image Faded(Image source)
        {
            var bmp = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var m = new System.Drawing.Imaging.ColorMatrix(new[]
            {
                new[] { 0.30f, 0.30f, 0.30f, 0, 0 },
                new[] { 0.59f, 0.59f, 0.59f, 0, 0 },
                new[] { 0.11f, 0.11f, 0.11f, 0, 0 },
                new[] { 0f, 0, 0, 0.45f, 0 },
                new[] { 0f, 0, 0, 0, 1 }
            });
            using (var g = Graphics.FromImage(bmp))
            using (var attrs = new System.Drawing.Imaging.ImageAttributes())
            {
                attrs.SetColorMatrix(m);
                g.DrawImage(source, new Rectangle(0, 0, bmp.Width, bmp.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
            }
            return bmp;
        }

        /// <summary>What happens to this app, in one plain sentence that follows the two switches.</summary>
        static string Summary(TvApp app, bool canClose)
        {
            // Kept short so it fits beside the switches; the column headings carry the rest.
            if (!app.OpenInTv) return "Won't open in TV mode";
            if (!canClose) return "Opens in TV mode · you close it";
            if (!app.CloseOnPc) return "Opens in TV mode · stays open";
            return "Opens in TV mode · closes in PC mode";
        }

        void ShowAddMenu(Control anchor)
        {
            var menu = new ContextMenuStrip { Renderer = new ThemedMenuRenderer(), Font = Sc.Body(), ImageScalingSize = new Size(Sc.S(18), Sc.S(18)) };
            int added = 0;
            foreach (var preset in AppCatalog.Presets(Sc.S(18)))
            {
                if (Settings.TvApps.Any(a => a.Key == preset.Path.ToLowerInvariant())) continue;
                var c = preset;
                var item = new ToolStripMenuItem(c.Name, c.Image, delegate { BeginInvoke((MethodInvoker)delegate { AddApp(c); }); });
                item.Padding = new Padding(Sc.S(2));
                menu.Items.Add(item);
                added++;
            }
            if (added > 0) menu.Items.Add(new ToolStripSeparator());
            var other = new ToolStripMenuItem("Choose another app...", null, delegate { BeginInvoke((MethodInvoker)delegate { PickApp(); }); });
            other.Padding = new Padding(Sc.S(2));
            menu.Items.Add(other);
            menu.Closed += delegate { BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); };
            menu.Show(anchor, new Point(anchor.Width - menu.PreferredSize.Width, anchor.Height + Sc.S(4)));
        }

        void PickApp()
        {
            AppChoice picked = null;
            using (var picker = new AppPicker(UiNative.DpiOf(Handle)))
                if (picker.ShowDialog(this) == DialogResult.OK) picked = picker.Result;
            if (picked != null) AddApp(picked);
        }

        void AddApp(AppChoice c)
        {
            if (Settings.TvApps.Any(a => a.Key == c.Path.Trim().ToLowerInvariant()))
            {
                SetStatus(c.Name + " is already in the list.", false);
                return;
            }
            Settings.TvApps.Add(new TvApp { Name = c.Name, Path = c.Path, Args = c.Args ?? "", CloseOnPc = AppLauncher.CanClose(c.Path) });
            SaveQuietly();
            RebuildAppCard(-1, null);
            SetStatus("TV mode will open " + c.Name + ".", false);
        }

        void RemoveApp(TvApp app)
        {
            int index = Settings.TvApps.IndexOf(app);
            Settings.TvApps.Remove(app);
            SaveQuietly();
            RebuildAppCard(Math.Min(index, Settings.TvApps.Count - 1), "openApp");
            SetStatus("Removed " + AppLauncher.NameOf(app) + ".", false);
        }

        void EditAppOptions(TvApp app)
        {
            using (var dialog = new AppStartOptions(UiNative.DpiOf(Handle), app))
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
            SaveQuietly();
            RebuildAppCard(Settings.TvApps.IndexOf(app), "appOptions");
        }

        void RebuildAppCard(int index, string action)
        {
            appCard.Dispose();
            appCard = null;
            LayoutMain();
            FocusAppAction(index, action);
        }

        void FocusAppAction(int index, string action)
        {
            var target = index >= 0 && index < appRows.Controls.Count && action != null
                ? appRows.Controls[index].Controls[action] : null;
            (target ?? addAppButton).Focus();
        }

        /// <summary>After the window grows (more apps), keep it fully on its screen.</summary>
        void KeepOnScreen()
        {
            if (!IsHandleCreated || !Visible) return;
            var area = Screen.FromHandle(Handle).WorkingArea;
            int top = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height));
            if (top != Top) Top = top;
        }

        // ---------------- tray

        void BuildTray()
        {
            trayMenu = new ContextMenuStrip { Renderer = new ThemedMenuRenderer(), ShowImageMargin = true };
            var scale = new Scaler(Native.PrimaryDpi());
            trayMenu.Font = scale.Body();
            trayPc = new ToolStripMenuItem("PC mode", null, delegate { DoSwitch(Mode.PC); });
            trayTv = new ToolStripMenuItem("TV mode", null, delegate { DoSwitch(Mode.TV); });
            trayMenu.Items.Add(trayPc);
            trayMenu.Items.Add(trayTv);
            trayMenu.Items.Add("TV mode without apps", null, delegate { DoSwitch(Mode.TV, false); });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Open " + Program.AppName, null, delegate { ShowWindow(); });
            trayMenu.Items.Add("Settings...", null, delegate { ShowWindow(); OpenSettings(); });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Exit", null, delegate { exiting = true; Close(); });
            foreach (ToolStripItem it in trayMenu.Items) it.Padding = new Padding(scale.S(4));
            trayMenu.Opening += delegate
            {
                trayPc.Checked = currentMode == Mode.PC;
                trayTv.Checked = currentMode == Mode.TV;
            };

            tray = new NotifyIcon { Icon = trayIcon, Text = Program.AppName, Visible = true, ContextMenuStrip = trayMenu };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        }

        // ---------------- window plumbing

        protected override void SetVisibleCore(bool value)
        {
            if (!allowShow)
            {
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!RegisterToggleHotkey())
                SetStatus("The hotkey " + Settings.HotkeyText + " is already used by another app. Pick another one in Settings.", true);
            if (startCommand != null)
            {
                string cmd = startCommand;
                startCommand = null;
                BeginInvoke((MethodInvoker)delegate { RunCommand(cmd); });
            }
        }

        /// <summary>Runs a switch asked for by a desktop shortcut, exactly as the hotkey or buttons would.</summary>
        void RunCommand(string cmd)
        {
            if (cmd == null) return;
            if (setupOpen) { SetStatus("Finish or close the setup wizard before switching modes.", true); return; }
            Mode mode = cmd == "pc" ? Mode.PC : cmd == "toggle" ? Mode.Unknown : Mode.TV;
            if (mode == Mode.Unknown)
            {
                mode = Mode.TV;
                try { mode = Modes.Opposite(); } catch { }
            }
            DoSwitch(mode, cmd != "tv-no-apps");
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (Settings.SetupPending) BeginInvoke((MethodInvoker)OpenSetup);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_TOGGLE)
            {
                Mode target = Mode.TV;
                try { target = Modes.Opposite(); } catch { }
                DoSwitch(target);
            }
            else if (m.Msg == Program.ShowWindowMessage && Program.ShowWindowMessage != 0)
            {
                ShowWindow();
                return;
            }
            else if (m.Msg == Program.SwitchCommandMessage && Program.SwitchCommandMessage != 0)
            {
                string cmd = Program.CommandName(m.WParam.ToInt32());
                BeginInvoke((MethodInvoker)delegate { RunCommand(cmd); });
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F5) { RefreshAll(); e.Handled = true; }
            if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; } // hides to tray
            base.OnKeyDown(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!trayHintShown)
                {
                    trayHintShown = true;
                    tray.ShowBalloonTip(3000, Program.AppName + " is still running",
                        "Press " + Settings.HotkeyText + " any time to switch between PC and TV mode.", ToolTipIcon.Info);
                }
                return;
            }
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            UnregisterToggleHotkey();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            try { BeginInvoke((MethodInvoker)delegate { displayChangeTimer.Stop(); displayChangeTimer.Start(); }); } catch { }
        }

        void ShowWindow()
        {
            allowShow = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            RefreshAll();
        }

        // ---------------- hotkey (also used by the settings dialog)

        public bool RegisterToggleHotkey()
        {
            UnregisterToggleHotkey();
            hotkeyRegistered = Native.RegisterHotKey(Handle, HOTKEY_TOGGLE, Settings.HotkeyMods | Native.MOD_NOREPEAT, Settings.HotkeyKey);
            return hotkeyRegistered;
        }

        public void UnregisterToggleHotkey()
        {
            if (hotkeyRegistered) Native.UnregisterHotKey(Handle, HOTKEY_TOGGLE);
            hotkeyRegistered = false;
        }

        /// <summary>Tries a new hotkey; keeps the old one if the new one is taken. Returns an error message or null.</summary>
        public string TryChangeHotkey(uint mods, Keys key)
        {
            bool isFKey = key >= Keys.F1 && key <= Keys.F24;
            if ((mods & (Native.MOD_CONTROL | Native.MOD_ALT)) == 0 && !isFKey)
                return "Use Ctrl and/or Alt together with a key (an F-key on its own also works).";
            if (!Native.RegisterHotKey(Handle, 99, mods | Native.MOD_NOREPEAT, (uint)key))
                return "That combination is already used by another app. Try another one.";
            Native.UnregisterHotKey(Handle, 99);
            Settings.HotkeyMods = mods;
            Settings.HotkeyKey = (uint)key;
            SaveQuietly();
            RegisterToggleHotkey();
            UpdateModeIndicators(null);
            return null;
        }

        void OpenSettings()
        {
            if (settingsDialog != null && !settingsDialog.IsDisposed) { settingsDialog.Activate(); return; }
            settingsDialog = new SettingsDialog(this, UiNative.DpiOf(Handle));
            settingsDialog.FormClosed += delegate { settingsDialog = null; RegisterToggleHotkey(); UpdateModeIndicators(null); };
            settingsDialog.Show(this);
        }

        public void OpenSetup()
        {
            if (setupOpen) return;
            if ((appWorker != null && appWorker.IsAlive) || !SetupSession.TryEnter())
            {
                SetStatus("Wait for the current mode switch to finish before opening setup.", true);
                return;
            }
            setupOpen = true;
            try
            {
                using (var wizard = new SetupWizard(UiNative.DpiOf(Handle)))
                {
                    wizard.ShowDialog(this);
                    if (Settings.SetupPending)
                    {
                        Settings.SetupPending = false;
                        SaveQuietly();
                    }
                    RefreshAll();
                    if (!string.IsNullOrEmpty(wizard.ResultMessage))
                        SetStatus(wizard.ResultMessage, wizard.ResultError);
                }
            }
            finally
            {
                setupOpen = false;
                SetupSession.Exit();
            }
        }

        // ---------------- switching

        /// <summary>The setup from before the last switch to TV mode, while "Keep this setup?" is waiting for an answer.</summary>
        PreviousSetup pendingRevert;

        void DoSwitch(Mode mode, bool launchApps = true)
        {
            if (setupOpen) return;
            if (!SetupSession.TryEnter())
            {
                SetStatus("Another mode switch is in progress.", true);
                return;
            }
            // Switching again while "Keep this setup?" is up counts as an answer: keep, then switch.
            Osd.Dismiss();
            pendingRevert = null;
            string title = Modes.Name(mode) + " MODE";
            try
            {
                SetStatus("Switching to " + Modes.Name(mode) + " mode...", false);
                statusToast.Update();

                // Safety net: remember the current setup so it can come back if the TV shows no picture.
                PreviousSetup before = null;
                if (mode == Mode.TV && Settings.ConfirmTvSwitch && currentMode != Mode.TV)
                    before = PreviousSetup.Capture();

                string refreshNote;
                bool usedLayout = Modes.Switch(mode, out refreshNote);
                switchVersion++;
                string prefix = "Switched to " + Modes.Name(mode) + " mode" + (usedLayout ? " (saved layout)" : "") + ". "
                    + (refreshNote != null ? refreshNote + ". " : "");
                SetStatus(prefix, false);

                var p = Settings.For(mode);
                bool audio = !string.IsNullOrEmpty(p.AudioId);
                var appsToOpen = Settings.TvApps.Where(a => a.OpenInTv).ToList();
                bool openApps = mode == Mode.TV && launchApps && appsToOpen.Count > 0;
                bool closeApps = mode == Mode.PC && Settings.TvApps.Any(a => a.CloseOnPc);

                // Ask "Keep this setup?" on the new screen. Apps wait for the answer: a full-screen app like Steam Big
                // Picture would cover the question, and there's no point opening apps on a screen with no picture.
                Osd.Confirm question = null;
                if (before != null)
                {
                    pendingRevert = before;
                    question = new Osd.Confirm
                    {
                        Keep = delegate
                        {
                            if (pendingRevert != before) return;
                            pendingRevert = null;
                            SetStatus("Kept TV mode.", false);
                            if (openApps) RunAppsInBackground(true);
                        },
                        Revert = delegate
                        {
                            if (pendingRevert != before) return;
                            pendingRevert = null;
                            RevertSwitch(before);
                        }
                    };
                }

                // Screens go blank for a moment during the switch; show the message once they're back.
                ShowOsdSoon(mode, title, usedLayout ? "Saved layout restored" : "", question);
                if (!launchApps) SetOsdLine(1, "App launches skipped", false);
                if (audio)
                {
                    SetOsdLine(0, "Sound: " + p.AudioName + "...", false);
                    SwitchAudioInBackground(p.AudioId, p.AudioName, prefix, true);
                }
                if (openApps)
                {
                    string names = appsToOpen.Count == 1 ? AppLauncher.NameOf(appsToOpen[0]) : appsToOpen.Count + " apps";
                    if (question != null) SetOsdLine(1, names + " will open when you keep this", false);
                    else
                    {
                        SetOsdLine(1, "Opening " + names + "...", false);
                        RunAppsInBackground(true);
                    }
                }
                else if (closeApps) RunAppsInBackground(false);
            }
            catch (Exception ex)
            {
                bool refused = ex is DisplayManager.SwitchRefusedException;
                SetStatus(ex.Message + (refused ? " Details: " + SwitchLog.FilePath : ""), true);
                Osd.ShowMessage(Mode.Unknown, "Couldn't switch", ex.Message, true);
            }
            finally { SetupSession.Exit(); }
            RefreshAll();
            refreshTimer.Stop();
            refreshTimer.Start();
        }

        // The message waits ~1s for the screens to come back; results arriving meanwhile are folded into it.
        // Below the title it has up to two lines: [0] sound, [1] TV app. With neither, it shows osdBase.
        System.Windows.Forms.Timer osdDelay;
        string osdTitle, osdBase;
        Mode osdMode;
        readonly string[] osdLines = new string[2];
        bool osdError;

        string OsdDetail()
        {
            var lines = osdLines.Where(l => !string.IsNullOrEmpty(l)).ToList();
            return lines.Count > 0 ? string.Join("\n", lines) : osdBase;
        }

        void ShowOsdSoon(Mode mode, string title, string baseDetail, Osd.Confirm question = null)
        {
            if (osdDelay != null) { osdDelay.Stop(); osdDelay.Dispose(); }
            osdMode = mode;
            osdTitle = title;
            osdBase = baseDetail;
            osdLines[0] = osdLines[1] = null;
            osdError = false;
            osdDelay = new System.Windows.Forms.Timer { Interval = 900 };
            osdDelay.Tick += delegate
            {
                osdDelay.Stop();
                osdDelay.Dispose();
                osdDelay = null;
                Osd.ShowMessage(osdMode, osdTitle, OsdDetail(), osdError, question);
            };
            osdDelay.Start();
        }

        /// <summary>"Go back" (or no answer): restores the screens, sound and mode from before the switch to TV mode.</summary>
        void RevertSwitch(PreviousSetup before)
        {
            if (!SetupSession.TryEnter())
            {
                SetStatus("Couldn't go back: another switch is in progress.", true);
                return;
            }
            try
            {
                switchVersion++; // stops a TV sound switch that's still waiting in the background
                string warning = before.Restore();
                Settings.LastMode = before.LastMode;
                SaveQuietly();
                if (Settings.LaptopRefreshFollowsPower)
                {
                    try { DisplayManager.ApplyLaptopRefreshForPower(); } catch { }
                }
                string msg = "Your previous screens are back." + (warning != null ? " " + warning : "");
                SetStatus(msg, warning != null);
                Osd.ShowMessage(before.LastMode == Mode.PC ? Mode.PC : Mode.Unknown, "Went back", msg, warning != null);
            }
            catch (Exception ex)
            {
                SetStatus("Couldn't go back: " + ex.Message, true);
                Osd.ShowMessage(Mode.Unknown, "Couldn't go back", ex.Message, true);
            }
            finally { SetupSession.Exit(); }
            RefreshAll();
        }

        /// <summary>Sets one line of the message, whether it is still waiting to appear or already up. False if it already closed.</summary>
        bool SetOsdLine(int index, string text, bool error)
        {
            osdLines[index] = text;
            osdError |= error;
            if (osdDelay != null) return true;
            return Osd.UpdateDetail(OsdDetail(), osdError);
        }

        void SwitchAudioInBackground(string id, string name, string prefix, bool fromSwitch)
        {
            SetStatus(prefix + "Waiting for sound output: " + name + "...", false);
            int version = switchVersion;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool ok;
                // Gives up quietly if the switch is undone or replaced meanwhile ("Go back" restores the old sound).
                Func<bool> undone = () => fromSwitch && version != switchVersion;
                try { ok = AudioManager.SetDefault(id, 10000, out err, undone); }
                catch (Exception ex) { ok = false; err = ex.Message; }
                if (!ok && err == null) return;
                if (err != null && !ok) err = err + " (" + name + ")";
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (ok)
                        {
                            SetStatus(prefix + "Sound: " + name, false);
                            if (fromSwitch) SetOsdLine(0, "Sound: " + name, false);
                        }
                        else
                        {
                            SetStatus(prefix + err, true);
                            if (!fromSwitch || !SetOsdLine(0, err, true))
                                Osd.ShowMessage(Mode.Unknown, "Sound not switched", err, true);
                        }
                        RefreshAudio();
                    });
                }
                catch { } // window closed meanwhile
            });
        }

        /// <summary>Opens (TV) or closes (PC) all TV apps at the same time, off the UI thread, then reports on screen.</summary>
        void RunAppsInBackground(bool open)
        {
            int version = switchVersion;
            var apps = Settings.TvApps.Select(a => new TvApp
            {
                Name = a.Name, Path = a.Path, Args = a.Args, CloseOnPc = a.CloseOnPc, OpenInTv = a.OpenInTv,
                WaitForPrimary = a.WaitForPrimary, WaitForAudio = a.WaitForAudio
            }).ToList();
            var tvKeys = Settings.Tv.Keys;
            string audioId = Settings.Tv.AudioId;
            var previous = appWorker;
            var results = new List<AppLauncher.Result>();
            appWorker = new Thread(delegate ()
            {
                if (previous != null) previous.Join();
                if (open && version != switchVersion) return;
                if (open) Thread.Sleep(1200); // let the TV finish switching so the apps open there
                AppLauncher.RunAll(open, apps, tvKeys, audioId, r =>
                {
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            if (version == switchVersion) OnAppResult(open, results, r);
                        });
                    }
                    catch { } // window closed meanwhile
                }, () => open && version != switchVersion);
            });
            appWorker.IsBackground = true;
            appWorker.Start();
        }

        void OnAppResult(bool open, List<AppLauncher.Result> results, AppLauncher.Result r)
        {
            results.Add(r);
            AppendStatus(r.Message + ".", r.Error);

            // One short line on screen for all apps: the first problem, or what was opened/closed.
            var errors = results.Where(x => x.Error).ToList();
            string line;
            if (errors.Count > 0)
                line = errors[0].Message + (results.Count > 1 ? "  (+" + (results.Count - 1) + " more)" : "");
            else if (results.Count == 1)
                line = r.Message;
            else
                line = (open ? "Opened " : "Closed ") + results.Count + " apps";
            if (!SetOsdLine(1, line, errors.Count > 0) && r.Error)
                Osd.ShowMessage(Mode.Unknown, open ? "App not opened" : "App still open", r.Message, true);
        }

        void SetStatus(string text, bool error)
        {
            if (statusError && !error) return;
            string message = text.Trim();
            bool changed = message != statusText || error != statusError;
            statusText = message;
            statusError = error;
            statusTimer.Stop();
            if (!error && message.Length > 0) statusTimer.Start();
            statusToast.Present(statusText, statusError, ClientSize);
            if (changed) statusToast.Announce();
        }

        void AppendStatus(string text, bool error)
        {
            SetStatus(statusText + " " + text, error || statusError);
        }

        void DismissStatus()
        {
            statusTimer.Stop();
            statusText = "";
            statusError = false;
            statusToast.Present(statusText, statusError, ClientSize);
        }

        void SaveQuietly()
        {
            try { Settings.Save(); }
            catch (Exception ex) { SetStatus("Couldn't save settings: " + ex.Message, true); }
        }

        // ---------------- profile editing

        void SaveScreens(ProfileUi ui)
        {
            var p = Settings.For(ui.Mode);
            p.Screens = ui.Screens.Rows.Where(r => r.Checked).Select(r => new ScreenRef { Key = r.Key, Name = r.SaveName }).ToList();
            // A saved layout only makes sense for the exact screens it was saved with.
            bool layoutDropped = p.Layout != null && !p.Layout.Keys.SetEquals(p.Keys);
            if (layoutDropped) p.Layout = null;
            SaveQuietly();

            if (p.Screens.Count == 0)
                SetStatus("The " + Modes.Name(ui.Mode) + " profile has no screens - tick at least one.", true);
            else
                SetStatus(Modes.Name(ui.Mode) + " profile: " + string.Join(", ", p.Screens.Select(s => ShortName(s.Name)))
                    + (layoutDropped ? ". The saved layout was cleared because the screens changed." : ""), false);
            UpdateLayoutLabel(ui);
            UpdateModeIndicators(null);
        }

        void SaveCurrentLayout(ProfileUi ui)
        {
            List<DisplayTarget> displays;
            SavedLayout layout;
            try
            {
                displays = DisplayManager.GetDisplays();
                layout = DisplayManager.CaptureLayout();
            }
            catch (Exception ex) { SetStatus(ex.Message, true); return; }

            var p = Settings.For(ui.Mode);
            p.Screens = displays.Where(d => d.Active).Select(d => new ScreenRef { Key = d.Key, Name = d.DisplayName }).ToList();
            p.Layout = layout;
            SaveQuietly();
            RefreshAll();
            SetStatus("Saved to the " + Modes.Name(ui.Mode) + " profile: " + layout.Summary, false);
        }

        void ForgetLayout(ProfileUi ui)
        {
            Settings.For(ui.Mode).Layout = null;
            SaveQuietly();
            UpdateLayoutLabel(ui);
            SetStatus(Modes.Name(ui.Mode) + " profile will use the layout Windows remembers.", false);
        }

        void ShowLayoutMenu(ProfileUi ui)
        {
            bool saved = Settings.For(ui.Mode).Layout != null;
            var menu = new ContextMenuStrip { Renderer = new ThemedMenuRenderer(), Font = Sc.Body(), ShowImageMargin = false };
            menu.Items.Add(saved ? "Save again" : "Save", null, delegate { SaveCurrentLayout(ui); });
            menu.Items.Add("Forget", null, delegate { ForgetLayout(ui); }).Enabled = saved;
            menu.Closed += delegate { BeginInvoke((MethodInvoker)delegate { menu.Dispose(); }); };
            menu.Show(ui.LayoutMenu, new Point(ui.LayoutMenu.Width - menu.PreferredSize.Width, ui.LayoutMenu.Height + Sc.S(4)));
        }

        void UpdateLayoutLabel(ProfileUi ui)
        {
            var layout = Settings.For(ui.Mode).Layout;
            ui.Layout.ForeColor = layout != null ? Theme.Fg : Theme.Muted;
            ui.Layout.Text = layout != null ? layout.CompactSummary : "Windows picks the layout";
            ui.LayoutTip.SetToolTip(ui.Layout, layout != null ? layout.Summary : "");
        }

        static string ShortName(string displayName)
        {
            int i = displayName.LastIndexOf("  (", StringComparison.Ordinal);
            return i > 0 ? displayName.Substring(0, i) : displayName;
        }

        static string ScreenConnection(string name)
        {
            int suffix = name.LastIndexOf("  (", StringComparison.Ordinal);
            return suffix >= 0 && name.EndsWith(")", StringComparison.Ordinal)
                ? name.Substring(suffix + 3, name.Length - suffix - 4) : "";
        }

        void OnAudioChanged(ProfileUi ui)
        {
            var item = ui.Audio.SelectedEntry;
            string id = item.Id;
            string name = id == "" ? "" : item.Name;
            var p = Settings.For(ui.Mode);
            p.AudioId = id;
            p.AudioName = name;
            SaveQuietly();

            if (id == "")
            {
                SetStatus(Modes.Name(ui.Mode) + " mode will leave the sound output as it is.", false);
                return;
            }
            // If we're already in that mode, apply the choice right away.
            if (currentMode == ui.Mode) SwitchAudioInBackground(id, name, "", false);
            else SetStatus("Saved: " + Modes.Name(ui.Mode) + " mode will play sound on " + name + ".", false);
        }

        // ---------------- refresh

        void FillScreens(ProfileUi ui, List<DisplayTarget> displays)
        {
            var p = Settings.For(ui.Mode);
            var keys = p.Keys;
            var rows = new List<CheckList.Row>();
            foreach (var d in displays)
                rows.Add(new CheckList.Row
                {
                    Key = d.Key, SaveName = d.DisplayName, Text = ShortName(d.DisplayName) + "  ·  " + d.Connection,
                    Checked = keys.Contains(d.Key), Glyph = Theme.ScreenGlyph(d.Connection), Active = d.Active
                });
            // Screens saved in the profile but not plugged in right now (e.g. the TV while it's off).
            foreach (var s in p.Screens)
            {
                if (displays.Any(d => d.Key == s.Key)) continue;
                rows.Add(new CheckList.Row
                {
                    Key = s.Key, SaveName = s.Name, Text = ShortName(s.Name), Checked = true, Dim = true,
                    Glyph = Theme.ScreenGlyph(ScreenConnection(s.Name)), Detail = "NOT CONNECTED"
                });
            }
            ui.Screens.SetRows(rows);
        }

        void FillAudio(ProfileUi ui, List<AudioDevice> outputs)
        {
            var p = Settings.For(ui.Mode);
            ui.Audio.SetOutputs(outputs, p.AudioId, p.AudioName);
        }

        void RefreshAudio()
        {
            if (pcUi == null) return;
            if (pcUi.Audio.DroppedDown || tvUi.Audio.DroppedDown) return;
            List<AudioDevice> outputs;
            try { outputs = AudioManager.GetOutputs(); }
            catch (Exception ex) { SetStatus("Couldn't read sound devices: " + ex.Message, true); return; }
            FillAudio(pcUi, outputs);
            FillAudio(tvUi, outputs);
        }

        void RefreshAll()
        {
            if (pcUi == null) return;
            List<DisplayTarget> displays;
            try { displays = DisplayManager.GetDisplays(); }
            catch (Exception ex)
            {
                if (appCard == null)
                {
                    FillScreens(pcUi, new List<DisplayTarget>());
                    FillScreens(tvUi, new List<DisplayTarget>());
                    UpdateLayoutLabel(pcUi);
                    UpdateLayoutLabel(tvUi);
                    UpdateSetupCard(null);
                    LayoutMain();
                }
                SetStatus(ex.Message, true);
                return;
            }

            FillScreens(pcUi, displays);
            FillScreens(tvUi, displays);
            UpdateLayoutLabel(pcUi);
            UpdateLayoutLabel(tvUi);
            UpdateModeIndicators(displays);
            RefreshAudio();
        }

        /// <param name="displays">Reuse an existing query, or null to query again.</param>
        void UpdateModeIndicators(List<DisplayTarget> displays)
        {
            try
            {
                if (displays == null) displays = DisplayManager.GetDisplays();
                currentMode = Modes.Current(displays);
            }
            catch { currentMode = Mode.Unknown; }
            if (btnPc == null) return;

            string hk = Settings.HotkeyText;
            btnPc.Active = currentMode == Mode.PC;
            btnTv.Active = currentMode == Mode.TV;
            btnPc.Subtitle = btnPc.Active ? "Active now" : "Switch  ·  " + hk;
            btnTv.Subtitle = btnTv.Active ? "Active now" : "Switch  ·  " + hk;
            btnPc.AccessibleDescription = btnPc.Subtitle;
            btnTv.AccessibleDescription = btnTv.Subtitle;
            btnPc.Invalidate();
            btnTv.Invalidate();

            UpdateSetupCard(displays);
            LayoutMain();
            pill.Text = setupHeading.Text.Length == 0 && currentMode == Mode.Unknown ? "Custom setup" : "";
            pill.Visible = pill.Text.Length > 0;
            pill.Fill = Theme.Hover;
            pill.TextFg = Theme.Muted;
            pill.Fit(Sc);
            pill.Invalidate();

            string mode = currentMode == Mode.TV ? "TV mode" : currentMode == Mode.PC ? "PC mode" : "ready";
            string trayText = Program.AppName + " - " + mode + " (" + hk + ")";
            tray.Text = trayText.Length <= 63 ? trayText : Program.AppName + " - " + mode;
        }
    }

    /// <summary>The screens, sound output and mode in use before a switch, so "Go back" can restore them.</summary>
    class PreviousSetup
    {
        public SavedLayout Layout;
        public string AudioId;
        public Mode LastMode;

        /// <summary>Snapshot of what's on now, or null if it can't be read (then the switch simply isn't confirmed).</summary>
        public static PreviousSetup Capture()
        {
            try
            {
                var p = new PreviousSetup { Layout = DisplayManager.CaptureLayout(), LastMode = Settings.LastMode };
                try { p.AudioId = AudioManager.GetDefaultId(); } catch { }
                return p;
            }
            catch (Exception ex)
            {
                SwitchLog.Write("Couldn't remember the current setup before switching, so the switch won't ask to confirm: " + ex.Message);
                return null;
            }
        }

        /// <summary>Puts the screens and sound back (same way the setup wizard does). Returns a warning, or null if all went back.</summary>
        public string Restore()
        {
            string warning = null;
            bool restored;
            try { restored = DisplayManager.ApplyLayout(Layout, false); }
            catch { restored = false; }
            if (!restored)
            {
                // The exact layout no longer fits (a screen was unplugged): turn the same screens back on, Windows picks the layout.
                var keys = Layout.Keys;
                DisplayManager.Apply(d => keys.Contains(d.Key), false);
                warning = "Windows chose the layout for the screens that are still connected.";
            }
            if (!string.IsNullOrEmpty(AudioId))
            {
                try
                {
                    string error;
                    if (AudioManager.GetDefaultId() != AudioId && !AudioManager.SetDefault(AudioId, 3000, out error))
                        warning = (warning != null ? warning + " " : "") + "Couldn't restore the sound output. " + error;
                }
                catch (Exception ex) { warning = (warning != null ? warning + " " : "") + "Couldn't restore the sound output. " + ex.Message; }
            }
            return warning;
        }
    }

    // ------------------------------------------------------------------ Settings
    class SettingsDialog : ThemedForm
    {
        readonly MainForm main;
        HotkeyBox hotkey;
        Label hint, logStatus;

        public SettingsDialog(MainForm main, int dpi) : base(dpi)
        {
            this.main = main;
            Text = "Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            BuildUi();
        }

        protected override void BuildUi()
        {
            if (hotkey != null) hotkey.SetRecording(false);
            ClearUi();
            const float w = 460;
            ClientSize = new Size(Sc.S(w), Sc.S(496));

            Caption(this, "Switch hotkey", 24, 24, w - 48);
            hotkey = Place(this, new HotkeyBox { Font = Sc.Body(true), Combo = Settings.HotkeyText }, 24, 48, w - 48, 40);
            hotkey.RecordingChanged += delegate
            {
                // Release the hotkey while recording, so pressing the current combo doesn't switch screens.
                if (hotkey.Recording) main.UnregisterToggleHotkey(); else main.RegisterToggleHotkey();
                SetHint(hotkey.Recording ? "Press Ctrl and/or Alt with a key. Esc cancels." : "Toggles between PC and TV mode from anywhere. Click to change it.", false);
            };
            hotkey.Recorded += (mods, key) =>
            {
                string err = main.TryChangeHotkey(mods, key);
                if (err != null) { SetHint(err, true); return; }
                hotkey.Combo = Settings.HotkeyText;
                hotkey.SetRecording(false);
                SetHint("Saved. Press " + Settings.HotkeyText + " to switch.", false);
            };
            hint = AddLabel(this, "", 24, 96, w - 48, 24, Sc.Small(), Theme.Muted);
            SetHint("Toggles between PC and TV mode from anywhere. Click to change it.", false);

            Caption(this, "General", 24, 136, w - 48);
            var startup = Place(this, new Toggle { Text = "Start with Windows", Font = Sc.Body(), ForeColor = Theme.Fg }, 24, 160, w - 48, 24);
            try { startup.SetQuietly(Settings.StartWithWindows); } catch { }
            startup.CheckedChanged += delegate
            {
                try { Settings.StartWithWindows = startup.Checked; }
                catch (Exception ex) { SetHint("Couldn't change startup setting: " + ex.Message, true); }
            };
            AddLabel(this, "Runs quietly in the tray, so the hotkey always works.", 74, 184, w - 98, 24, Sc.Small(), Theme.Muted);

            var refresh = Place(this, new Toggle { Text = "Laptop refresh rate follows charger / battery", Font = Sc.Body(), ForeColor = Theme.Fg }, 24, 220, w - 48, 24);
            refresh.SetQuietly(Settings.LaptopRefreshFollowsPower);
            refresh.CheckedChanged += delegate
            {
                Settings.LaptopRefreshFollowsPower = refresh.Checked;
                try { Settings.Save(); } catch (Exception ex) { SetHint("Couldn't save settings: " + ex.Message, true); return; }
                if (!refresh.Checked) return;
                try
                {
                    string note = DisplayManager.ApplyLaptopRefreshForPower();
                    if (note != null) SetHint(note, false);
                }
                catch (Exception ex) { SetHint(ex.Message, true); }
            };
            AddLabel(this, "Highest rate on the charger, " + DisplayManager.BatteryRefreshHz + "Hz on battery, like G-Helper. Applied after every switch.",
                74, 244, w - 98, 32, Sc.Small(), Theme.Muted);

            var confirm = Place(this, new Toggle { Text = "Ask to keep TV mode", Font = Sc.Body(), ForeColor = Theme.Fg }, 24, 288, w - 48, 24);
            confirm.SetQuietly(Settings.ConfirmTvSwitch);
            confirm.CheckedChanged += delegate
            {
                Settings.ConfirmTvSwitch = confirm.Checked;
                try { Settings.Save(); } catch (Exception ex) { SetHint("Couldn't save settings: " + ex.Message, true); }
            };
            AddLabel(this, "After switching to TV mode, press Keep (or Enter). If you don't within 15 seconds - say the TV shows no picture - your previous screens come back.",
                74, 312, w - 98, 48, Sc.Small(), Theme.Muted);

            var setup = Place(this, new FlatButton { Text = "Setup wizard", Font = Sc.Body() }, 24, 384, 128, 32);
            setup.Click += delegate
            {
                Close();
                main.BeginInvoke((MethodInvoker)main.OpenSetup);
            };
            var log = Place(this, new FlatButton { Text = "Open switch log", Font = Sc.Body() }, 164, 384, 132, 32);
            log.Click += delegate { OpenSwitchLog(); };
            logStatus = AddLabel(this, "", 24, 424, w - 48, 24, Sc.Small(), Theme.Muted);
            AddLabel(this, "About " + Program.AppName + " · Version " + Application.ProductVersion,
                24, 448, w - 48, 24, Sc.Small(), Theme.Muted, ContentAlignment.MiddleLeft);
            var done = Place(this, new FlatButton { Style = FlatButton.Kind.Primary, Text = "Done", Font = Sc.Body(true) }, w - 24 - 96, 384, 96, 32);
            done.Click += delegate { Close(); };
            ActiveControl = done;
        }

        void OpenSwitchLog()
        {
            logStatus.ForeColor = Theme.Muted;
            logStatus.Text = "";
            if (!File.Exists(SwitchLog.FilePath))
            {
                logStatus.Text = "No switch log has been written yet.";
                return;
            }
            try
            {
                using (var process = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(SwitchLog.FilePath) { UseShellExecute = true })) { }
            }
            catch (Exception ex)
            {
                logStatus.ForeColor = Theme.Danger;
                logStatus.Text = "Couldn't open the switch log. " + ex.Message;
            }
        }

        void SetHint(string text, bool error)
        {
            hint.Text = text;
            hint.ForeColor = error ? Theme.Danger : Theme.Muted;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape && !hotkey.Recording) { Close(); e.Handled = true; }
            base.OnKeyDown(e);
        }
    }

    // ------------------------------------------------------------------ App picker
    class AppPicker : ThemedForm
    {
        List<AppChoice> all = new List<AppChoice>();
        bool loaded;
        ListView list;
        TextBox search;
        ImageList images;
        public AppChoice Result;

        public AppPicker(int dpi) : base(dpi)
        {
            Text = "Choose an app for TV mode";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BuildUi();
            Shown += delegate { search.Focus(); LoadInBackground(); };
        }

        protected override void BuildUi()
        {
            string query = search != null ? search.Text : "";
            ClearUi();
            if (images != null) images.Dispose();
            const float w = 480;
            ClientSize = new Size(Sc.S(w), Sc.S(560));

            var box = Place(this, new TextField(Sc, query, "Search apps"), 16, 16, w - 32, 40);
            search = box.Input;
            Native.SetPlaceholder(search, "Search apps");
            search.TextChanged += delegate { Fill(); };
            search.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Down && list.Items.Count > 0) { list.Focus(); e.Handled = true; }
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Choose(); }
            };

            int iconPx = Sc.S(20);
            images = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(iconPx, iconPx) };
            images.Images.Add("blank", new Bitmap(iconPx, iconPx));
            // A taller row image gives the rows some breathing room (rows are as tall as the image list).
            var rowSpacer = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(1, Sc.S(30)) };
            list = Place(this, new ListView
            {
                View = View.Details, HeaderStyle = ColumnHeaderStyle.None, FullRowSelect = true, MultiSelect = false,
                HideSelection = false, SmallImageList = rowSpacer, BackColor = Theme.Card, ForeColor = Theme.Fg,
                BorderStyle = BorderStyle.None, Font = Sc.Body(), AccessibleName = "Available apps"
            }, 16, 68, w - 32, 420);
            list.Columns.Add("App", list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
            Native.ApplyScrollbarTheme(list);
            // Draw rows ourselves: Windows' own selection is a light bar that clashes with the dark theme.
            list.OwnerDraw = true;
            list.DrawColumnHeader += (s, e) => { e.DrawDefault = true; };
            ListViewItem hovered = null;
            list.MouseMove += (s, e) =>
            {
                var item = list.GetItemAt(e.X, e.Y);
                if (hovered == item) return;
                hovered = item;
                list.Invalidate();
            };
            list.MouseLeave += delegate { hovered = null; list.Invalidate(); };
            list.DrawItem += (s, e) =>
            {
                bool sel = e.Item.Selected;
                var bounds = new Rectangle(0, e.Bounds.Top, list.ClientSize.Width, e.Bounds.Height);
                var fill = e.Item == hovered && e.Item.Tag != null ? Theme.Hover : sel ? Theme.AccentSoft : Theme.Card;
                using (var b = new SolidBrush(fill)) e.Graphics.FillRectangle(b, bounds);
                if (sel) using (var bar = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(bar, 0, bounds.Top + Sc.S(6), Sc.S(3), bounds.Height - Sc.S(12));
                int x = Sc.S(12);
                Image img = e.Item.ImageKey != null && images.Images.ContainsKey(e.Item.ImageKey) ? images.Images[e.Item.ImageKey] : null;
                if (img != null && e.Item.Tag != null)
                {
                    e.Graphics.DrawImage(img, x, bounds.Top + (bounds.Height - img.Height) / 2, img.Width, img.Height);
                    x += img.Width + Sc.S(12);
                }
                TextRenderer.DrawText(e.Graphics, e.Item.Text, list.Font, new Rectangle(x, bounds.Top, bounds.Width - x, bounds.Height),
                    e.Item.Tag != null ? Theme.Fg : Theme.Muted, fill,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                if (list.Focused && e.Item.Focused)
                {
                    e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    Theme.DrawFocus(e.Graphics, bounds, Sc.F);
                }
            };
            list.DrawSubItem += (s, e) => { };
            list.ItemSelectionChanged += delegate { list.Invalidate(); };
            list.GotFocus += delegate { list.Invalidate(); };
            list.LostFocus += delegate { list.Invalidate(); };
            list.DoubleClick += delegate { Choose(); };
            list.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) Choose(); };

            var browse = Place(this, new FlatButton { Style = FlatButton.Kind.Ghost, Text = "Not listed? Browse for a file...", Font = Sc.Body(), TextAlignLeft = true, Radius = 6 },
                16, 504, 230, 34);
            browse.Click += delegate { Browse(); };
            var ok = Place(this, new FlatButton { Style = FlatButton.Kind.Primary, Text = "Choose", Font = Sc.Body(true) }, w - 16 - 100 - 8 - 88, 504, 100, 32);
            ok.Click += delegate { Choose(); };
            var cancel = Place(this, new FlatButton { Text = "Cancel", Font = Sc.Body() }, w - 16 - 88, 504, 88, 32);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            CancelButton = null;
            KeyPreview = true;

            if (loaded) { AddImages(); Fill(); }
            else list.Items.Add(new ListViewItem("Loading apps...") { ForeColor = Theme.Muted });
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; e.Handled = true; }
            base.OnKeyDown(e);
        }

        /// <summary>Reading the Start menu and icons takes a few seconds, so do it without freezing the window.</summary>
        void LoadInBackground()
        {
            int iconPx = Sc.S(20);
            var worker = new Thread(delegate ()
            {
                List<AppChoice> apps;
                try { apps = AppCatalog.AllApps(iconPx); }
                catch { apps = new List<AppChoice>(); }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        all = apps;
                        loaded = true;
                        AddImages();
                        Fill();
                    });
                }
                catch { } // picker closed before loading finished
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA); // the Shell objects used for Store apps want STA
            worker.Start();
        }

        void AddImages()
        {
            for (int i = 0; i < all.Count; i++)
                if (all[i].Image != null) images.Images.Add("i" + i, all[i].Image);
        }

        void Fill()
        {
            if (!loaded) return;
            string q = search.Text.Trim();
            list.BeginUpdate();
            list.Items.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                if (q.Length > 0 && all[i].Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                list.Items.Add(new ListViewItem(all[i].Name, all[i].Image != null ? "i" + i : "blank") { Tag = all[i] });
            }
            if (list.Items.Count == 0)
                list.Items.Add(new ListViewItem("No apps match \"" + q + "\"") { ForeColor = Theme.Muted });
            list.EndUpdate();
            if (list.Items.Count > 0 && list.Items[0].Tag != null)
            {
                list.Items[0].Selected = true;
                list.Items[0].Focused = true;
            }
            // Start at the top. Done after layout, otherwise the list keeps the scroll position of the last added row.
            BeginInvoke((MethodInvoker)delegate
            {
                if (list.IsDisposed || list.Items.Count == 0) return;
                list.TopItem = list.Items[0];
                list.EnsureVisible(0);
            });
        }

        void Choose()
        {
            if (list.SelectedItems.Count == 0 || !(list.SelectedItems[0].Tag is AppChoice)) return;
            Result = (AppChoice)list.SelectedItems[0].Tag;
            DialogResult = DialogResult.OK;
        }

        void Browse()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "App to open in TV mode",
                Filter = "Apps and shortcuts (*.exe;*.lnk;*.url;*.bat;*.cmd)|*.exe;*.lnk;*.url;*.bat;*.cmd|All files (*.*)|*.*",
                DereferenceLinks = false
            })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Result = new AppChoice
                {
                    Name = Path.GetFileNameWithoutExtension(dlg.FileName),
                    Path = dlg.FileName,
                    Image = AppCatalog.IconFor(dlg.FileName, Sc.S(20))
                };
                DialogResult = DialogResult.OK;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && images != null) images.Dispose();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ App start options
    class AppStartOptions : ThemedForm
    {
        TextBox box;
        Toggle primary, audio;
        readonly TvApp app;
        readonly bool hasArguments;
        string value;
        bool waitForPrimary, waitForAudio;

        public AppStartOptions(int dpi, TvApp app) : base(dpi)
        {
            this.app = app;
            hasArguments = AppLauncher.CanClose(app.Path) && !AppLauncher.IsSteam(app.Path);
            value = app.Args;
            waitForPrimary = app.WaitForPrimary;
            waitForAudio = app.WaitForAudio;
            Text = "Start options for " + AppLauncher.NameOf(app);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            KeyPreview = true;
            BuildUi();
        }

        protected override void BuildUi()
        {
            if (box != null) value = box.Text;
            if (primary != null) waitForPrimary = primary.Checked;
            if (audio != null) waitForAudio = audio.Checked;
            ClearUi();
            const float w = 470;
            float y = 16;
            if (hasArguments)
            {
                AddLabel(this, "Command-line arguments", 16, y, w - 32, 16, Sc.Body(), Theme.Muted);
                var frame = Place(this, new TextField(Sc, value ?? "", "Command-line arguments"), 16, y + 24, w - 32, 32);
                box = frame.Input;
                Native.SetPlaceholder(box, "For example, --fullscreen");
                y += 72;
            }
            else
            {
                // Explain why there's no arguments box, rather than leaving it to look missing.
                AddLabel(this, AppLauncher.IsSteam(app.Path) ? "Steam Big Picture doesn't take command-line arguments."
                    : "Store apps and web links don't take command-line arguments.", 16, y, w - 32, 24, Sc.Body(), Theme.Muted);
                y += 32;
            }

            primary = Place(this, new Toggle { Text = "Wait for a TV profile screen to become the main display",
                Font = Sc.Body(), ForeColor = Theme.Fg, Surface = BackColor }, 16, y, w - 32, 24);
            primary.SetQuietly(waitForPrimary);
            audio = Place(this, new Toggle { Text = "Wait for the TV sound output to become the default",
                Font = Sc.Body(), ForeColor = Theme.Fg, Surface = BackColor }, 16, y + 32, w - 32, 24);
            audio.SetQuietly(waitForAudio);
            AddLabel(this, "Apps are skipped after 12 seconds if a selected check is still pending.",
                16, y + 64, w - 32, 16, Sc.Small(), Theme.Muted);
            AddLabel(this, "The sound check needs an output selected in the TV profile.",
                16, y + 88, w - 32, 16, Sc.Small(), Theme.Muted);
            y += 120;
            ClientSize = new Size(Sc.S(w), Sc.S(y + 48));
            var ok = Place(this, new FlatButton { Style = FlatButton.Kind.Primary, Text = "Save", Font = Sc.Body(true) }, w - 200, y, 88, 32);
            ok.Click += delegate { SaveOptions(); };
            var cancel = Place(this, new FlatButton { Text = "Cancel", Font = Sc.Body() }, w - 104, y, 88, 32);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; };
            ActiveControl = (Control)box ?? primary;
        }

        void SaveOptions()
        {
            if (box != null) app.Args = box.Text.Trim();
            app.WaitForPrimary = primary.Checked;
            app.WaitForAudio = audio.Checked;
            DialogResult = DialogResult.OK;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { SaveOptions(); e.Handled = e.SuppressKeyPress = true; }
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; e.Handled = true; }
            base.OnKeyDown(e);
        }
    }

    // ------------------------------------------------------------------ On-screen message
    /// <summary>
    /// A large message shown briefly in the middle of the main screen, then faded out. Click-through, never steals focus.
    /// With a <see cref="Confirm"/> it instead asks "Keep this setup?" with a countdown, and takes focus so
    /// Enter keeps and Esc goes back; if nobody answers (e.g. the TV shows no picture), it goes back by itself.
    /// </summary>
    class Osd : Form
    {
        public class Confirm
        {
            public int Seconds = 15;
            public Action Keep, Revert;
        }

        static Osd current;

        readonly Label lblDetail;
        readonly System.Windows.Forms.Timer timer;
        int elapsed;
        const int TickMs = 30;
        int holdMs = 2200; // how long the message stays before fading (longer for errors)

        readonly Confirm confirm;
        Label lblCountdown;
        bool decided;

        public static void ShowMessage(Mode mode, string title, string detail, bool error, Confirm confirm = null)
        {
            // A message replaced by a newer one is not an answer: its Keep/Revert simply never run.
            if (current != null && !current.IsDisposed) current.Close();
            current = new Osd(mode, title, detail, error, confirm);
            current.Show();
            if (confirm != null)
            {
                current.Activate();
                Native.SetForegroundWindow(current.Handle);
            }
        }

        /// <summary>Closes a pending "Keep this setup?" question without answering it.</summary>
        public static void Dismiss()
        {
            if (current != null && !current.IsDisposed && current.confirm != null) { current.decided = true; current.Close(); }
        }

        /// <summary>Updates the second line if the message is still up. Returns false if it already closed.</summary>
        public static bool UpdateDetail(string detail, bool error)
        {
            if (current == null || current.IsDisposed) return false;
            current.lblDetail.Text = detail;
            if (error) current.lblDetail.ForeColor = Theme.Danger;
            if (current.confirm == null) current.elapsed = 0; // don't restart a countdown
            current.Opacity = 0.97;
            return true;
        }

        Osd(Mode mode, string title, string detail, bool error, Confirm confirm)
        {
            this.confirm = confirm;
            var sc = new Scaler(Native.PrimaryDpi()); // sized for the main screen, where it appears
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.Card;
            Opacity = 0.97;
            // Errors carry a plain-language explanation: give them more room, size the box to the text,
            // and keep them up longer so there's time to read.
            var detailFont = sc.Body();
            int width = sc.S(error ? 470 : 380);
            int textH = Math.Max(sc.S(60), TextRenderer.MeasureText(detail ?? "", detailFont, new Size(width - sc.S(40), 0),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height + sc.S(6));
            int questionH = confirm != null ? sc.S(100) : 0; // countdown line + buttons
            Size = new Size(width, sc.S(122) + textH + questionH + sc.S(16));
            if (error) holdMs = 6000;

            var area = Native.PrimaryWorkArea();
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            Region = Region.FromHrgn(Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, sc.S(24), sc.S(24)));

            Color accent = error ? Theme.Danger : Theme.Accent;
            Controls.Add(new Panel { Left = 0, Top = 0, Width = Width, Height = sc.S(4), BackColor = accent });

            string glyph = error ? Theme.GlyphWarning : mode == Mode.TV ? Theme.GlyphTv : mode == Mode.PC ? Theme.GlyphPc : Theme.GlyphRefresh;
            Controls.Add(new Label
            {
                Text = glyph, Left = 0, Top = sc.S(22), Width = Width, Height = sc.S(48), TextAlign = ContentAlignment.MiddleCenter,
                Font = sc.Icons(38), ForeColor = accent, BackColor = Theme.Card, UseMnemonic = false
            });
            Controls.Add(new Label
            {
                Text = title, Left = 0, Top = sc.S(74), Width = Width, Height = sc.S(42), TextAlign = ContentAlignment.MiddleCenter,
                Font = sc.Title(), ForeColor = Theme.Fg, BackColor = Theme.Card, UseMnemonic = false
            });
            lblDetail = new Label
            {
                Text = detail, Left = sc.S(20), Top = sc.S(122), Width = Width - sc.S(40), Height = textH, TextAlign = ContentAlignment.TopCenter,
                Font = detailFont, ForeColor = error ? Theme.Danger : Theme.Muted, BackColor = Theme.Card, UseMnemonic = false
            };
            Controls.Add(lblDetail);

            if (confirm != null)
            {
                int top = sc.S(122) + textH + sc.S(4);
                lblCountdown = new Label
                {
                    Left = sc.S(20), Top = top, Width = Width - sc.S(40), Height = sc.S(24), TextAlign = ContentAlignment.MiddleCenter,
                    Font = sc.Body(true), ForeColor = Theme.Fg, BackColor = Theme.Card, UseMnemonic = false
                };
                Controls.Add(lblCountdown);
                int bw = sc.S(140), bh = sc.S(40), gap = sc.S(12), by = top + sc.S(38);
                var back = new FlatButton { Text = "Go back", Font = sc.Body(), Radius = 10 };
                back.SetBounds(Width / 2 - gap / 2 - bw, by, bw, bh);
                back.Click += delegate { Decide(false); };
                var keep = new FlatButton { Style = FlatButton.Kind.Primary, Text = "Keep", Font = sc.Body(true), Radius = 10 };
                keep.SetBounds(Width / 2 + gap / 2, by, bw, bh);
                keep.Click += delegate { Decide(true); };
                Controls.Add(back);
                Controls.Add(keep);
                KeyPreview = true;
                ActiveControl = keep;
                ShowCountdown();
            }

            timer = new System.Windows.Forms.Timer { Interval = TickMs };
            timer.Tick += delegate
            {
                elapsed += TickMs;
                if (confirm != null && !decided)
                {
                    ShowCountdown();
                    if (elapsed >= confirm.Seconds * 1000) Decide(false); // nobody answered: probably no picture
                    return;
                }
                if (elapsed < holdMs) return;
                Opacity -= 0.07;
                if (Opacity <= 0.05) { timer.Stop(); Close(); }
            };
            timer.Start();
        }

        void ShowCountdown()
        {
            int left = Math.Max(0, confirm.Seconds - elapsed / 1000);
            lblCountdown.Text = "Keep this setup?  Going back in " + left + " s";
        }

        void Decide(bool keep)
        {
            if (decided) return;
            decided = true;
            timer.Stop();
            Close();
            var action = keep ? confirm.Keep : confirm.Revert;
            if (action != null) action();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (confirm != null && !decided)
            {
                if (e.KeyCode == Keys.Escape) { Decide(false); e.Handled = true; }
                else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { Decide(true); e.Handled = e.SuppressKeyPress = true; }
            }
            base.OnKeyDown(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiNative.RoundCorners(Handle);
        }

        // A plain message never takes focus; the "Keep this setup?" question does, so Enter / Esc work.
        protected override bool ShowWithoutActivation { get { return confirm == null; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x8;     // WS_EX_TOOLWINDOW (no taskbar / Alt+Tab entry), WS_EX_TOPMOST
                if (confirm == null)
                    cp.ExStyle |= 0x08000000  // WS_EX_NOACTIVATE: never takes focus from a game or video
                                | 0x20;       // WS_EX_TRANSPARENT: clicks go through
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
