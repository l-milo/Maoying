using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PlayerShell
{
    public class MainForm : Form
    {
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MinMaxInfo
        {
            public NativePoint ptReserved;
            public NativePoint ptMaxSize;
            public NativePoint ptMaxPosition;
            public NativePoint ptMinTrackSize;
            public NativePoint ptMaxTrackSize;
        }

        // Keep WS_CAPTION/WS_THICKFRAME so DWM keeps shadow, rounded corners, Aero Snap & edge resize;
        // WM_NCCALCSIZE strips the non-client title bar area so the page paints to the very top pixel.
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= (0x00C00000 | 0x00040000 | 0x00020000 | 0x00010000); // WS_CAPTION | WS_THICKFRAME | MIN/MAXIMIZEBOX
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_NCCALCSIZE = 0x0083, WM_GETMINMAXINFO = 0x0024, WM_NCHITTEST = 0x0084;
            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_GETMINMAXINFO)
            {
                base.WndProc(ref m);
                try
                {
                    Rectangle wa = Screen.FromHandle(Handle).WorkingArea;
                    IntPtr ptr = m.LParam;
                    MinMaxInfo mmi = (MinMaxInfo)Marshal.PtrToStructure(ptr, typeof(MinMaxInfo));
                    mmi.ptMaxPosition.x = wa.Left;
                    mmi.ptMaxPosition.y = wa.Top;
                    mmi.ptMaxSize.x = wa.Width;
                    mmi.ptMaxSize.y = wa.Height;
                    mmi.ptMinTrackSize.x = MinimumSize.Width;
                    mmi.ptMinTrackSize.y = MinimumSize.Height;
                    Marshal.StructureToPtr(mmi, ptr, true);
                }
                catch { }
                return;
            }
            if (m.Msg == WM_NCHITTEST && WindowState != FormWindowState.Maximized)
            {
                base.WndProc(ref m);
                if (m.Result.ToInt64() != 1) return; // only adjust client-area points near outer border
                try
                {
                    long lp = m.LParam.ToInt64();
                    int sx = (short)(lp & 0xFFFF), sy = (short)((lp >> 16) & 0xFFFF);
                    Rectangle r = RectangleToClient(new Rectangle(0, 0, Width, Height));
                    Point pt = PointToClient(new Point(sx, sy));
                    bool L = pt.X - r.Left < 6, R = r.Right - pt.X <= 6, T = pt.Y - r.Top < 4, B = r.Bottom - pt.Y <= 6;
                    if (L && T) m.Result = (IntPtr)13;
                    else if (R && T) m.Result = (IntPtr)14;
                    else if (L && B) m.Result = (IntPtr)16;
                    else if (R && B) m.Result = (IntPtr)17;
                    else if (L) m.Result = (IntPtr)10;
                    else if (R) m.Result = (IntPtr)11;
                    else if (T) m.Result = (IntPtr)12;
                    else if (B) m.Result = (IntPtr)15;
                }
                catch { }
                return;
            }
            base.WndProc(ref m);
        }

        private void NotifyWinState()
        {
            try { PostToWeb(new { type = "winState", maximized = WindowState == FormWindowState.Maximized }); } catch { }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (IsHandleCreated) NotifyWinState();
        }

        public void WinMinimize()
        {
            Action a = () => { try { if (!IsDisposed) WindowState = FormWindowState.Minimized; } catch { } };
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
        }
        public void WinToggleMaximize()
        {
            Action a = () => { try { if (!IsDisposed) WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; } catch { } };
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
        }
        public void WinClose()
        {
            Action a = () => { try { if (!IsDisposed) Close(); } catch { } };
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
        }
        public void StartNativeDrag()
        {
            Action a = () =>
            {
                try
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    ReleaseCapture();
                    SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
                }
                catch { }
            };
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
        }

        private WebView2 _web;
        private bool _wv2BootstrapTried = false;
        private Bridge _bridge;
        private MpvPlayerForm _activePlayer;
        private Control _startShield;
        private System.Windows.Forms.Timer _startupRevealTimer;
        private bool _startupRevealed = false;
        private long _navCompletedTickMs = 0;

        // Solid opaque native panel placed in front of WebView2 during cold start. _web stays Visible=true
        // underneath so Chromium never throttles requestAnimationFrame for an invisible controller.
        private sealed class SolidShieldPanel : Panel
        {
            public SolidShieldPanel()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true);
                UpdateStyles();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                using (var b = new SolidBrush(BackColor)) e.Graphics.FillRectangle(b, ClientRectangle);
            }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                e.Graphics.Clear(BackColor);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyTitleBarTheme(GetSavedTheme());
        }

        private static string GetSavedTheme()
        {
            try { return Storage.Settings != null && Storage.Settings.Theme == "dark" ? "dark" : "light"; }
            catch { return "light"; }
        }

        private static Color ThemeBgColor(string theme)
        {
            return theme == "dark" ? Color.FromArgb(12, 12, 15) : Color.FromArgb(245, 242, 236);
        }

        public void ApplyTitleBarTheme(string theme)
        {
            try
            {
                if (IsDisposed || Disposing) return;
                if (InvokeRequired)
                {
                    try { BeginInvoke(new Action(() => ApplyTitleBarTheme(theme))); } catch { }
                    return;
                }
                try
                {
                    Color bg = ThemeBgColor(theme);
                    BackColor = bg;
                    if (_web != null) _web.DefaultBackgroundColor = bg;
                    if (_startShield != null) { _startShield.BackColor = bg; _startShield.Invalidate(); }
                }
                catch { }
                if (!IsHandleCreated) return;
                bool isDark = theme == "dark";
                int darkFlag = isDark ? 1 : 0;
                if (DwmSetWindowAttribute(Handle, 20, ref darkFlag, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, 19, ref darkFlag, sizeof(int));
                // Rounded corners on Windows 11 (no native caption bar is drawn).
                int corner = 2;
                try { DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int)); } catch { }
                const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0100);
            }
            catch (Exception ex) { try { Storage.Log("ApplyTitleBarTheme err: " + ex.Message); } catch { } }
        }

        public MainForm()
        {
            Storage.Log("MainForm ctor begin processMs=" + Program.ElapsedMs());
            Text = "猫影";
            Width = 1360;
            Height = 860;
            MinimumSize = new Size(1060, 680);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = ThemeBgColor(GetSavedTheme());
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            try
            {
                if (File.Exists(Application.ExecutablePath))
                    Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = ThemeBgColor(GetSavedTheme()) };
            Controls.Add(_web);

            Color shieldBg = ThemeBgColor(GetSavedTheme());
            _startShield = new SolidShieldPanel { Dock = DockStyle.Fill, BackColor = shieldBg, TabStop = false };
            Controls.Add(_startShield);
            _startShield.BringToFront();
            _startupRevealTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _startupRevealTimer.Tick += (s, e) => RevealStartup("5s-fallback");
            _startupRevealTimer.Start();

            _bridge = new Bridge(this);
            Storage.Log("MainForm ctor done (startup shield in front) processMs=" + Program.ElapsedMs());

            Load += async (s, e) =>
            {
                ApplyTitleBarTheme(GetSavedTheme());
                await InitWebAsync();
            };
        }

        private async Task InitWebAsync()
        {
            try
            {
                string uiDir = Path.Combine(AppContext.BaseDirectory, "ui");
                Directory.CreateDirectory(uiDir);
                string udf = Path.Combine(Storage.DataDir, "webview2");
                Directory.CreateDirectory(udf);

                Storage.Log("InitWeb begin processMs=" + Program.ElapsedMs());
                var env = await CoreWebView2Environment.CreateAsync(null, udf);
                Storage.Log("InitWeb CreateAsync done processMs=" + Program.ElapsedMs());
                await _web.EnsureCoreWebView2Async(env);
                try { _web.DefaultBackgroundColor = ThemeBgColor(GetSavedTheme()); } catch { }
                Storage.Log("InitWeb EnsureCoreWebView2Async done processMs=" + Program.ElapsedMs());

                var cs = _web.CoreWebView2;
                cs.Settings.IsStatusBarEnabled = false;
                cs.Settings.AreBrowserAcceleratorKeysEnabled = false;
                cs.Settings.AreDevToolsEnabled = false;
                cs.Settings.IsZoomControlEnabled = false;
                cs.Settings.AreDefaultContextMenusEnabled = false;
                cs.Settings.IsSwipeNavigationEnabled = false;
                cs.NewWindowRequested += (s, e) => { e.Handled = true; };
                // r52: this bridge can edit sources, wipe history and install updates, so only our own virtual-host page may call
                // it or navigate this WebView (look-alike hosts, http, file drops into the window, iframes are all refused).
                try { _web.AllowExternalDrop = false; } catch { }
                cs.NavigationStarting += (s, e) => { if (!AppRules.IsAllowedWebOrigin(e.Uri, "player.app")) e.Cancel = true; };
                cs.FrameNavigationStarting += (s, e) => { if (!AppRules.IsAllowedWebOrigin(e.Uri, "player.app")) e.Cancel = true; };
                cs.WebMessageReceived += (s, e) =>
                {
                    if (!AppRules.IsAllowedWebOrigin(e.Source, "player.app")) return;
                    string raw = null;
                    try { raw = e.TryGetWebMessageAsString(); } catch { }
                    if (raw == null) raw = e.WebMessageAsJson;
                    _bridge.OnRawMessage(raw);
                };
                bool _autoUpdBootChecked = false;
                cs.NavigationCompleted += async (s, e) =>
                {
                    _navCompletedTickMs = Environment.TickCount64;
                    Storage.Log("WebView NavigationCompleted: " + e.IsSuccess + " " + e.WebErrorStatus + " processMs=" + Program.ElapsedMs());
                    try
                    {
                        await cs.ExecuteScriptAsync("document.title='猫影'; window.__psHost=true;");
                    }
                    catch { }
                    if (!_autoUpdBootChecked && e.IsSuccess)
                    {
                        _autoUpdBootChecked = true;
                        if (Storage.Settings != null && Storage.Settings.AutoCheckUpdate)
                        {
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(6000);
                                try
                                {
                                    if (!IsDisposed && Storage.Settings.AutoCheckUpdate)
                                        await AppUpdater.CheckAsync(PostToWeb, true);
                                }
                                catch { }
                            });
                        }
                    }
                };

                cs.SetVirtualHostNameToFolderMapping("player.app", uiDir, CoreWebView2HostResourceAccessKind.Allow);
                Storage.Log("InitWeb Navigate start processMs=" + Program.ElapsedMs());
                cs.Navigate("https://player.app/index.html");
            }
            catch (Exception ex)
            {
                Storage.Log("InitWeb failed: " + ex);
                RevealStartup("initweb-failed");
                if (!_wv2BootstrapTried)
                {
                    _wv2BootstrapTried = true;
                    bool nowAvailable = await TryAutoInstallWebView2Async();
                    if (nowAvailable)
                    {
                        try { BeginInvoke(new Action(() => { _ = InitWebAsync(); })); return; } catch { }
                    }
                }
                MessageBox.Show(this, "网页内核初始化失败：\n" + ex.Message + "\n\n请安装 Microsoft Edge WebView2 Runtime 后重试。\n官方下载：https://developer.microsoft.com/microsoft-edge/webview2/", "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task<bool> TryAutoInstallWebView2Async()
        {
            try
            {
                // Quick check first: already present -> let retry run immediately without downloading anything.
                try { string v = CoreWebView2Environment.GetAvailableBrowserVersionString(null); if (!string.IsNullOrWhiteSpace(v)) return true; } catch { }

                string tmpDir = Path.Combine(Path.GetTempPath(), "maoying_wv2_setup");
                Directory.CreateDirectory(tmpDir);
                string setupPath = Path.Combine(tmpDir, "MicrosoftEdgeWebview2Setup.exe");
                Storage.Log("WebView2 runtime missing -> downloading official bootstrapper...");
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(3) })
                {
                    byte[] bytes = await http.GetByteArrayAsync("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
                    File.WriteAllBytes(setupPath, bytes);
                }
                var psi = new System.Diagnostics.ProcessStartInfo(setupPath);
                psi.ArgumentList.Add("/silent");
                psi.ArgumentList.Add("/install");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    if (proc != null)
                    {
                        try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); }
                        catch (TimeoutException) { Storage.Log("WebView2 bootstrapper timeout"); }
                        Storage.Log("WebView2 bootstrapper finished, HasExited=" + proc.HasExited);
                    }
                }
                try { File.Delete(setupPath); } catch { }
                try { string v2 = CoreWebView2Environment.GetAvailableBrowserVersionString(null); return !string.IsNullOrWhiteSpace(v2); } catch { return false; }
            }
            catch (Exception ex2)
            {
                Storage.Log("WebView2 bootstrap err: " + ex2.Message);
                return false;
            }
        }

        public void PostToWeb(object obj)
        {
            if (IsDisposed || !IsHandleCreated) return;
            string json;
            try { json = JsonSerializer.Serialize(obj, AppServices.Camel); } catch { return; }
            Action act = () =>
            {
                try { if (_web.CoreWebView2 != null) _web.CoreWebView2.PostWebMessageAsJson(json); } catch { }
            };
            try
            {
                if (InvokeRequired) BeginInvoke(act); else act();
            }
            catch { }
        }

        public void OpenPlayerFromBridge(string sessionId, string candId, string lineFlag, int epIndex, double resumeSec, int lineIdx = -1, string lineUid = "")
        {
            Action open = () =>
            {
                try
                {
                    try { AppServices.SetPlaybackProbePause(false); } catch { }
                    var (s, cand) = AppServices.GetSessionCandidate(sessionId, candId);
                    if (cand == null)
                    {
                        MessageBox.Show(this, "这个详情页缓存已过期，请重新点进详情页。", "猫影提示");
                        return;
                    }
                    if (cand.Lines.Count == 0)
                    {
                        MessageBox.Show(this, "当前站点没有可播线路，请换一个站点或源。", "猫影提示");
                        return;
                    }

                    if (_activePlayer != null && !_activePlayer.IsDisposed)
                    {
                        try { _activePlayer.Close(); _activePlayer.Dispose(); } catch { }
                    }

                    int lIdx = -1;
                    if (!string.IsNullOrEmpty(lineUid))
                        lIdx = cand.Lines.FindIndex(x => x != null && x.LineUid == lineUid);
                    if (lIdx < 0 && lineIdx >= 0 && lineIdx < cand.Lines.Count)
                        lIdx = lineIdx;
                    if (lIdx < 0)
                    {
                        for (int i = 0; i < cand.Lines.Count; i++)
                        {
                            if (cand.Lines[i].Flag == lineFlag || cand.Lines[i].Name == lineFlag) { lIdx = i; break; }
                        }
                    }
                    if (lIdx < 0) lIdx = 0;

                    string sid = sessionId;
                    string realCandId = cand.Id;
                    var pf = new MpvPlayerForm(sid, realCandId, cand, lIdx, epIndex, resumeSec,
                        (lf, ei, sk, lix, luid) => AppServices.ResolveEpisodeAsync(sid, realCandId, lf, ei, sk, lix, luid));
                    _activePlayer = pf;
                    pf.FormClosed += (s1, e1) =>
                    {
                        try { AppServices.SetPlaybackProbePause(false); } catch { }
                        try
                        {
                            PostToWeb(new { type = "playerClosed", goHome = pf.GoHomeOnClose, favs = AppServices.GetFavsView(), history = AppServices.GetHistoryView() });
                        }
                        catch { }
                    };
                    pf.Show(this);
                    try { AppServices.SetPlaybackProbePause(true); } catch { }
                    pf.Focus();
                }
                catch (Exception ex)
                {
                    try { AppServices.SetPlaybackProbePause(false); } catch { }
                    MessageBox.Show(this, "打开猫影失败：\n" + ex.Message, "猫影提示");
                    Storage.Log("OpenPlayer error: " + ex);
                }
            };
            if (InvokeRequired) BeginInvoke(open); else open();
        }

        public void ActivateExistingWindow()
        {
            Action act = () =>
            {
                try
                {
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Show();
                    Activate();
                    if (Handle != IntPtr.Zero) { SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0040); }
                }
                catch { }
            };
            try { if (InvokeRequired) BeginInvoke(act); else act(); } catch { }
        }

        public void OnMainFirstPaint()
        {
            Action a = () => RevealStartup("first-paint");
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch { }
        }

        private void RevealStartup(string reason)
        {
            try
            {
                if (_startupRevealed || IsDisposed || Disposing) return;
                _startupRevealed = true;
                if (_startupRevealTimer != null)
                {
                    _startupRevealTimer.Stop();
                    _startupRevealTimer.Dispose();
                    _startupRevealTimer = null;
                }
                if (_startShield != null)
                {
                    _startShield.Visible = false;
                    if (Controls.Contains(_startShield)) Controls.Remove(_startShield);
                    _startShield.Dispose();
                    _startShield = null;
                }
                BackColor = ThemeBgColor(GetSavedTheme());
                if (_web != null) _web.DefaultBackgroundColor = BackColor;
                long navToLift = _navCompletedTickMs > 0 ? (Environment.TickCount64 - _navCompletedTickMs) : -1;
                Storage.Log("Startup shield lifted (" + reason + ") processMs=" + Program.ElapsedMs() + " navToLiftMs=" + navToLift);
                try { RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0100); } catch { }
            }
            catch (Exception ex) { Storage.Log("RevealStartup err: " + ex.Message); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                if (_startupRevealTimer != null) { _startupRevealTimer.Stop(); _startupRevealTimer.Dispose(); _startupRevealTimer = null; }
                if (_startShield != null) { try { Controls.Remove(_startShield); _startShield.Dispose(); } catch { } _startShield = null; }
            }
            catch { }
            try { if (_activePlayer != null && !_activePlayer.IsDisposed) _activePlayer.Close(); } catch { }
            try { AppServices.Shutdown(); } catch { }
            base.OnFormClosing(e);
        }

    }
}
