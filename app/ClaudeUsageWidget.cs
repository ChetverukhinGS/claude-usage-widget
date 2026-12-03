// Claude usage widget: a small always-on-top window with the limits shown on
// claude.ai > Settings > Usage, read from the same account API the page uses.
// The user signs in to claude.ai once inside the app (WebView2); the app never
// sees or stores the password, only WebView2's own cookies in its profile folder.
//
// Built by build.ps1 with the .NET Framework C# compiler (C# 5).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace ClaudeUsageWidget
{
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, @"Local\ClaudeUsageWidgetApp", out created))
            {
                if (!created) return;
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Widget widget = null;
                // Create the widget once the dispatcher runs, so awaits resume on the UI thread.
                app.Startup += delegate { widget = new Widget(app); };
                app.Run();
                GC.KeepAlive(widget);
            }
        }
    }

    internal static class Native
    {
        public const uint MonitorDefaultToNearest = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    }

    internal class LimitRow
    {
        public TextBlock Label, Percent, Reset;
        public Border Track, Fill;
    }

    internal class Settings
    {
        public double Left = double.NaN, Top = double.NaN;
        public bool AlwaysShow;

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageWidget"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.json"); } }
        public static string WebViewDir { get { return Path.Combine(Dir, "WebView2"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(FilePath));
                if (d.ContainsKey("left")) s.Left = Convert.ToDouble(d["left"]);
                if (d.ContainsKey("top")) s.Top = Convert.ToDouble(d["top"]);
                if (d.ContainsKey("alwaysShow")) s.AlwaysShow = Convert.ToBoolean(d["alwaysShow"]);
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var d = new Dictionary<string, object>();
                d["left"] = Left; d["top"] = Top; d["alwaysShow"] = AlwaysShow;
                File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(d));
            }
            catch { }
        }
    }

    public class Widget
    {
        // Colors of the meters on claude.ai > Settings > Usage
        const string Blue = "#257DE0", Amber = "#FBB315", Red = "#DC3C3D";
        const double BarWidth = 120;
        static readonly TimeSpan FetchEvery = TimeSpan.FromSeconds(30);

        // Runs on https://claude.ai in the hidden WebView2 and posts the usage back.
        const string FetchScript = @"(async () => {
  const post = o => chrome.webview.postMessage(JSON.stringify(o));
  try {
    const orgsRes = await fetch('/api/organizations', { credentials: 'include' });
    if (orgsRes.status === 401 || orgsRes.status === 403) return post({ auth: false });
    const orgs = await orgsRes.json();
    if (!Array.isArray(orgs) || orgs.length === 0) return post({ auth: false });
    const org = orgs.find(o => (o.capabilities || []).indexOf('chat') >= 0) || orgs[0];
    const res = await fetch('/api/organizations/' + org.uuid + '/usage', { credentials: 'include' });
    if (res.status === 401 || res.status === 403) return post({ auth: false });
    const u = await res.json();
    post({ auth: true, limits: u.limits || null, five_hour: u.five_hour || null, seven_day: u.seven_day || null });
  } catch (e) {
    post({ error: String(e) });
  }
})();";

        readonly Application app;
        readonly Settings settings = Settings.Load();
        readonly Window win = new Window();
        readonly StackPanel rows = new StackPanel();
        readonly List<LimitRow> rowCache = new List<LimitRow>();
        readonly BrushConverter brushes = new BrushConverter();

        Window loginWin;
        CoreWebView2Controller controller;
        CoreWebView2 web;
        bool loggingIn, ready, dragging;
        ArrayList lastLimits;
        DateTime lastOk = DateTime.MinValue;
        string status = "Подключение…";

        public Widget(Application app)
        {
            this.app = app;
            BuildWidget();
            BuildLoginWindow();

            var top = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            top.Tick += delegate { KeepOnTop(); };
            top.Start();

            var ui = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            ui.Tick += delegate { UpdateVisibility(); ClampToScreen(); Render(); };
            ui.Start();

            var fetch = new DispatcherTimer { Interval = FetchEvery };
            fetch.Tick += delegate { Fetch(); };
            fetch.Start();

            UpdateVisibility();
            Render();
            InitWebView();
        }

        // ---------- widget window ----------

        Brush B(string hex) { return (Brush)brushes.ConvertFromString(hex); }

        void BuildWidget()
        {
            win.WindowStyle = WindowStyle.None;
            win.AllowsTransparency = true;
            win.Background = Brushes.Transparent;
            win.Topmost = true;
            win.ShowInTaskbar = false;
            win.ResizeMode = ResizeMode.NoResize;
            win.SizeToContent = SizeToContent.WidthAndHeight;
            win.Title = "Claude limits";
            win.FontFamily = new FontFamily("Segoe UI");
            win.FontSize = 12;

            win.Content = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = B("#E6262624"),
                BorderBrush = B("#40FFFFFF"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5, 10, 5),
                Child = rows
            };

            var wa = SystemParameters.WorkArea;
            win.Left = double.IsNaN(settings.Left) ? wa.Right - 400 : settings.Left;
            win.Top = double.IsNaN(settings.Top) ? wa.Bottom - 90 : settings.Top;

            win.MouseLeftButtonDown += delegate
            {
                dragging = true;
                try { win.DragMove(); } catch { }
                dragging = false;
                ClampToScreen();
                settings.Left = win.Left; settings.Top = win.Top; settings.Save();
            };

            // The saved position is only known to be good once the window has a size.
            win.ContentRendered += delegate { ClampToScreen(); };

            var menu = new ContextMenu();
            menu.Items.Add(Item("Обновить сейчас", delegate { Fetch(); }));
            menu.Items.Add(Item("Открыть «Использование» на claude.ai", delegate { Process.Start("https://claude.ai/settings/usage"); }));
            var always = Item("Показывать, даже когда Claude закрыт", null);
            always.IsCheckable = true;
            always.IsChecked = settings.AlwaysShow;
            always.Click += delegate { settings.AlwaysShow = always.IsChecked; settings.Save(); UpdateVisibility(); };
            menu.Items.Add(always);
            menu.Items.Add(Item("Сменить аккаунт (стереть прошлый вход)", delegate { SwitchAccount(); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Закрыть виджет", delegate { Quit(); }));
            win.ContextMenu = menu;
        }

        static MenuItem Item(string header, RoutedEventHandler click)
        {
            var m = new MenuItem { Header = header };
            if (click != null) m.Click += click;
            return m;
        }

        LimitRow Row(int i)
        {
            while (rowCache.Count <= i)
            {
                var r = new LimitRow();
                var g = new Grid { Margin = new Thickness(0, rowCache.Count == 0 ? 0 : 2, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(BarWidth) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                r.Label = new TextBlock { Foreground = B("#F0EEE6"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                r.Fill = new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(2), Background = B(Blue) };
                r.Track = new Border { Width = BarWidth, Height = 4, CornerRadius = new CornerRadius(2), Background = B("#33257DE0"), VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true, Child = r.Fill };
                r.Percent = new TextBlock { Foreground = B("#F0EEE6"), TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                r.Reset = new TextBlock { Foreground = B("#9C9A92"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

                Grid.SetColumn(r.Label, 0); Grid.SetColumn(r.Track, 1); Grid.SetColumn(r.Percent, 2); Grid.SetColumn(r.Reset, 3);
                g.Children.Add(r.Label); g.Children.Add(r.Track); g.Children.Add(r.Percent); g.Children.Add(r.Reset);
                rows.Children.Add(g);
                rowCache.Add(r);
            }
            return rowCache[i];
        }

        static string FillFor(string severity, double pct)
        {
            var s = (severity ?? "").ToLowerInvariant();
            if (s == "critical" || s == "exceeded" || s == "limited" || s == "error" || s == "danger") return Red;
            if (s == "warning" || s == "high" || s == "approaching" || s == "caution") return Amber;
            if (s == "normal" || s == "low" || s == "ok") return Blue;
            return pct >= 95 ? Red : pct >= 80 ? Amber : Blue;
        }

        static string ResetText(object resetsAt)
        {
            DateTimeOffset t;
            if (resetsAt == null || !DateTimeOffset.TryParse(resetsAt.ToString(), out t)) return "";
            var mins = (int)Math.Round((t - DateTimeOffset.Now).TotalMinutes);
            if (mins <= 0) return "сброшен";
            int d = mins / 1440, h = (mins % 1440) / 60, m = mins % 60;
            if (d > 0) return string.Format("сброс — {0}д {1}ч", d, h);
            if (h > 0) return string.Format("сброс — {0}ч {1}м", h, m);
            return string.Format("сброс — {0}м", m);
        }

        // Only the two limits the widget shows: the session and the overall weekly one.
        // The account may report more (per-model weekly limits); those are left out.
        static Dictionary<string, object> FindLimit(ArrayList items, bool session)
        {
            if (items == null) return null;
            foreach (var o in items)
            {
                var l = o as Dictionary<string, object>;
                if (l == null) continue;
                var kind = Get(l, "kind") as string;
                if (session ? (kind == "session" || kind == "five_hour") : (kind == "weekly_all" || kind == "seven_day")) return l;
            }
            return null;
        }

        void Render()
        {
            for (int i = 0; i < 2; i++)
            {
                var r = Row(i);
                var l = FindLimit(lastLimits, i == 0);
                r.Label.Text = i == 0 ? "Сессия" : "Неделя";
                if (l == null)
                {
                    r.Fill.Width = 0; r.Percent.Text = "—"; r.Reset.Text = "";
                    continue;
                }
                double pct = 0;
                try { pct = Convert.ToDouble(Get(l, "percent")); } catch { }
                var fill = FillFor(Get(l, "severity") as string, pct);
                r.Fill.Width = Math.Max(4, BarWidth * Math.Min(100, Math.Max(0, pct)) / 100);
                r.Fill.Background = B(fill);
                r.Track.Background = B("#33" + fill.Substring(1));
                r.Percent.Text = Math.Round(pct) + "%";
                r.Reset.Text = ResetText(Get(l, "resets_at"));
            }

            // No caption: a problem (sign-in needed, no connection) shows only as a tooltip
            win.ToolTip = status;
        }

        static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        static bool ClaudeOpen()
        {
            foreach (var p in Process.GetProcessesByName("claude"))
            {
                try { if (p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(p.MainWindowTitle)) return true; }
                catch { }
            }
            return false;
        }

        void UpdateVisibility()
        {
            var show = settings.AlwaysShow || loggingIn || ClaudeOpen();
            if (show && !win.IsVisible) win.Show();
            else if (!show && win.IsVisible) win.Hide();
        }

        // Keeps the whole window on the monitor it sits on. The taskbar is fair game: the
        // widget is meant to be put right on it, so this clamps to the monitor's full
        // bounds, not its work area. It only stops the window from being dragged off the
        // desktop or stranded where a monitor used to be.
        void ClampToScreen()
        {
            if (dragging || double.IsNaN(win.Left) || double.IsNaN(win.Top)) return;
            double w = win.ActualWidth, h = win.ActualHeight;
            if (w <= 0 || h <= 0) return;

            double sx = 1, sy = 1;
            var src = PresentationSource.FromVisual(win);
            if (src != null && src.CompositionTarget != null) { sx = src.CompositionTarget.TransformToDevice.M11; sy = src.CompositionTarget.TransformToDevice.M22; }

            var r = new Native.RECT();
            r.Left = (int)Math.Round(win.Left * sx);
            r.Top = (int)Math.Round(win.Top * sy);
            r.Right = r.Left + (int)Math.Round(w * sx);
            r.Bottom = r.Top + (int)Math.Round(h * sy);

            var monitor = Native.MonitorFromRect(ref r, Native.MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return;
            var info = new Native.MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (!Native.GetMonitorInfo(monitor, ref info)) return;

            double left = info.rcMonitor.Left / sx, top = info.rcMonitor.Top / sy;
            double right = info.rcMonitor.Right / sx, bottom = info.rcMonitor.Bottom / sy;
            // Math.Max keeps the top-left corner on screen if the window is larger than the monitor.
            double x = Math.Min(Math.Max(win.Left, left), Math.Max(left, right - w));
            double y = Math.Min(Math.Max(win.Top, top), Math.Max(top, bottom - h));
            if (x == win.Left && y == win.Top) return;
            win.Left = x; win.Top = y;
            settings.Left = x; settings.Top = y; settings.Save();
        }

        void KeepOnTop()
        {
            // The taskbar puts itself above topmost windows when clicked: take the top back.
            if (!win.IsVisible) return;
            var hwnd = new WindowInteropHelper(win).Handle;
            Native.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0013); // HWND_TOPMOST; NOSIZE|NOMOVE|NOACTIVATE
        }

        void Quit()
        {
            try { if (controller != null) controller.Close(); } catch { }
            app.Shutdown();
        }

        // ---------- claude.ai session (WebView2) ----------

        void BuildLoginWindow()
        {
            loginWin = new Window
            {
                Title = "Claude Usage Widget — вход в claude.ai",
                Width = 520, Height = 720,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = true
            };
            loginWin.Closing += (s, e) => { e.Cancel = true; HideLogin(); };
            loginWin.SizeChanged += delegate { ResizeWebView(); };
            new WindowInteropHelper(loginWin).EnsureHandle();
        }

        void ResizeWebView()
        {
            if (controller == null) return;
            var src = PresentationSource.FromVisual(loginWin);
            double sx = 1, sy = 1;
            if (src != null && src.CompositionTarget != null) { sx = src.CompositionTarget.TransformToDevice.M11; sy = src.CompositionTarget.TransformToDevice.M22; }
            var content = loginWin.Content as FrameworkElement;
            double w = loginWin.ActualWidth, h = loginWin.ActualHeight;
            if (content != null) { w = content.ActualWidth; h = content.ActualHeight; }
            controller.Bounds = new System.Drawing.Rectangle(0, 0, (int)(w * sx), (int)(h * sy));
        }

        async void InitWebView()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Settings.WebViewDir, null);
                controller = await env.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(loginWin).Handle);
                controller.IsVisible = false;
                web = controller.CoreWebView2;
                web.Settings.AreDevToolsEnabled = false;
                web.WebMessageReceived += OnMessage;
                web.NavigationCompleted += OnNavigated;
                web.NewWindowRequested += (s, e) => { e.Handled = true; web.Navigate(e.Uri); };
                web.Navigate("https://claude.ai/robots.txt");
            }
            catch (Exception ex)
            {
                status = "Нет WebView2: " + ex.Message;
                Render();
            }
        }

        void OnNavigated(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            var url = web.Source ?? "";
            if (!url.StartsWith("https://claude.ai")) return;
            if (!loggingIn) { ready = true; Fetch(); return; }
            // While signing in: once the page leaves /login, check whether the session works.
            if (url.IndexOf("/login", StringComparison.OrdinalIgnoreCase) < 0 && url.IndexOf("/magic-link", StringComparison.OrdinalIgnoreCase) < 0)
            {
                ready = true;
                Fetch();
            }
        }

        void Fetch()
        {
            if (web == null || !ready) return;
            try { web.ExecuteScriptAsync(FetchScript); } catch { }
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString()); }
            catch { return; }

            if (msg.ContainsKey("error"))
            {
                status = "ошибка связи с claude.ai";
                Render();
                return;
            }
            if (!(Get(msg, "auth") is bool) || !(bool)Get(msg, "auth"))
            {
                status = "нужно войти в claude.ai";
                Render();
                if (!loggingIn) ShowLogin(false);
                return;
            }

            var limits = Get(msg, "limits") as ArrayList;
            if (limits == null || limits.Count == 0)
            {
                // Older shape: five_hour / seven_day with utilization
                limits = new ArrayList();
                foreach (var key in new[] { "five_hour", "seven_day" })
                {
                    var w = Get(msg, key) as Dictionary<string, object>;
                    if (w == null) continue;
                    var l = new Dictionary<string, object>();
                    l["kind"] = key; l["percent"] = Get(w, "utilization"); l["resets_at"] = Get(w, "resets_at");
                    limits.Add(l);
                }
            }
            lastLimits = limits;
            lastOk = DateTime.Now;
            status = null;
            if (loggingIn) HideLogin();
            Render();
        }

        void ShowLogin(bool switchAccount)
        {
            if (web == null) return;
            loggingIn = true;
            UpdateVisibility();
            loginWin.Show();
            loginWin.Activate();
            ResizeWebView();
            controller.IsVisible = true;
            web.Navigate(switchAccount ? "https://claude.ai/logout" : "https://claude.ai/login");
        }

        // Switching accounts wipes the stored session of the previous one (cookies and
        // site data in the app's own WebView2 profile), so only the account signed in
        // now is kept and shown.
        async void SwitchAccount()
        {
            if (web == null) return;
            ready = false;
            lastLimits = null;
            status = "нужно войти в claude.ai";
            Render();

            loggingIn = true;
            UpdateVisibility();
            loginWin.Show();
            loginWin.Activate();
            ResizeWebView();
            controller.IsVisible = true;

            try
            {
                web.Navigate("about:blank");
                await web.Profile.ClearBrowsingDataAsync();
            }
            catch
            {
                try { web.CookieManager.DeleteAllCookies(); }
                catch { }
            }
            web.Navigate("https://claude.ai/login");
        }

        void HideLogin()
        {
            loggingIn = false;
            if (controller != null) controller.IsVisible = false;
            loginWin.Hide();
            if (web != null && !(web.Source ?? "").EndsWith("/robots.txt")) web.Navigate("https://claude.ai/robots.txt");
            UpdateVisibility();
        }
    }
}
