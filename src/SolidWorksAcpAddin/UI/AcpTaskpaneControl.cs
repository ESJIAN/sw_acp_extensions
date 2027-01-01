using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SolidWorksAcpAddin.Acp;
using SolidWorksAcpAddin.Config;
using SolidWorksAcpAddin.SolidWorks;

namespace SolidWorksAcpAddin.UI
{
    [ComVisible(true)]
    [Guid("7C5B48D9-5D21-4E88-9F14-3B2E8A91C002")]
    [ProgId(PROG_ID)]
    public class AcpTaskpaneControl : UserControl
    {
        public const string PROG_ID = "SolidWorksAcpAddin.TaskpaneControl";

        private WebView2 _webView;
        private Label _statusFallbackLabel;
        private SelectionContextExtractor _selectionExtractor;
        private SolidWorksOperationsEngine _operationsEngine;
        private readonly AcpClientSession _acpSession;
        private AddinSettings _settings;
        private readonly SessionMemoryStore _memoryStore;
        private readonly Timer _selectionDebounceTimer;
        private ParentHostResizeWatcher _parentResizeWatcher;
        private bool _webViewInitStarted;
        private bool _uiReady;
        private volatile bool _isPromptRunning;
        private int _skillScanVersion;
        private string _lastObservedDocScopeKey = "";

        protected override Size DefaultSize => new Size(380, 760);

        #region Win32 Native Parent Bounds Sync

        private const int WM_SIZE = 0x0005;
        private const int WM_SHOWWINDOW = 0x0018;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_PARENTCHANGED = 0x0210;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        /// <summary>
        /// Watches the native SolidWorks MFC Task Pane parent HWND so that even when hosted via
        /// DisplayWindowFromHandlex64 (where WinForms Parent is null and DockStyle.Fill is inactive),
        /// our control always fills 100% of the Task Pane client area from the very first frame.
        /// </summary>
        private sealed class ParentHostResizeWatcher : NativeWindow
        {
            private readonly AcpTaskpaneControl _owner;

            public ParentHostResizeWatcher(AcpTaskpaneControl owner)
            {
                _owner = owner;
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg == WM_SIZE || m.Msg == WM_WINDOWPOSCHANGED || m.Msg == WM_SHOWWINDOW)
                {
                    _owner?.SyncBoundsToNativeParent();
                }
            }
        }

        public void BindToNativeTaskpaneHost()
        {
            if (!IsHandleCreated) CreateControl();
            EnsureParentWatcherAttached();
            SyncBoundsToNativeParent();
            EnsureWebViewInitStarted();
        }

        private void EnsureParentWatcherAttached()
        {
            if (!IsHandleCreated || Parent != null) return;
            IntPtr parentHwnd = GetParent(Handle);
            if (parentHwnd == IntPtr.Zero) return;

            if (_parentResizeWatcher == null)
            {
                _parentResizeWatcher = new ParentHostResizeWatcher(this);
            }
            if (_parentResizeWatcher.Handle != parentHwnd)
            {
                if (_parentResizeWatcher.Handle != IntPtr.Zero)
                {
                    _parentResizeWatcher.ReleaseHandle();
                }
                _parentResizeWatcher.AssignHandle(parentHwnd);
            }
        }

        private void SyncBoundsToNativeParent()
        {
            if (IsDisposed || !IsHandleCreated) return;

            // Only force Win32 parent rect sync when hosted directly inside a native Win32 container (Parent == null)
            if (Parent == null)
            {
                IntPtr parentHwnd = GetParent(Handle);
                if (parentHwnd != IntPtr.Zero && GetClientRect(parentHwnd, out RECT rc))
                {
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w > 20 && h > 20 && (Left != 0 || Top != 0 || Width != w || Height != h))
                    {
                        SetWindowPos(Handle, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                }
            }

            SyncChildWebViewBounds();
        }

        private void SyncChildWebViewBounds()
        {
            if (_webView != null && !_webView.IsDisposed)
            {
                Rectangle client = ClientRectangle;
                if (client.Width > 0 && client.Height > 0 && _webView.Bounds != client)
                {
                    _webView.Bounds = client;
                }
            }
        }

        #endregion

        public AcpTaskpaneControl()
        {
            SetStyle(ControlStyles.Opaque | ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            _settings = AddinSettings.LoadOrDefault();
            Color initialBg = ResolveHostBackgroundColor(_settings.themeMode);
            bool initialLight = IsLightTheme(_settings.themeMode);

            BackColor = initialBg;
            ForeColor = initialLight ? Color.FromArgb(30, 41, 59) : Color.FromArgb(231, 236, 243);
            Dock = DockStyle.Fill;
            Size = DefaultSize;

            _memoryStore = new SessionMemoryStore();
            _acpSession = new AcpClientSession();
            _acpSession.SetAutoApprovePermissions(_settings.autoApprovePermissions);
            _acpSession.SessionUpdated += OnAcpSessionUpdated;
            _acpSession.PermissionRequested += OnAcpPermissionRequested;
            _acpSession.DiagnosticLogged += OnAcpDiagnosticLogged;
            _acpSession.Disconnected += OnAcpDisconnected;

            _selectionDebounceTimer = new Timer { Interval = 140 };
            _selectionDebounceTimer.Tick += (s, e) =>
            {
                _selectionDebounceTimer.Stop();
                if (_settings != null && _settings.autoSyncSelection)
                {
                    PushSelectionSnapshotToUi(automatic: true);
                }
            };

            _statusFallbackLabel = new Label
            {
                Dock = DockStyle.Fill,
                BackColor = initialBg,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = initialLight ? Color.FromArgb(71, 85, 105) : Color.FromArgb(154, 165, 181),
                Text = "正在初始化 SolidWorks ACP 侧边栏..."
            };
            Controls.Add(_statusFallbackLabel);
            ApplyHostContainerTheme(_settings.themeMode);

            Load += (s, e) =>
            {
                SyncBoundsToNativeParent();
                EnsureWebViewInitStarted();
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            EnsureParentWatcherAttached();
            SyncBoundsToNativeParent();
            EnsureWebViewInitStarted();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                EnsureParentWatcherAttached();
                SyncBoundsToNativeParent();
                EnsureWebViewInitStarted();
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            SyncChildWebViewBounds();
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_SHOWWINDOW || m.Msg == WM_PARENTCHANGED || m.Msg == WM_WINDOWPOSCHANGED)
            {
                EnsureParentWatcherAttached();
                SyncBoundsToNativeParent();
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var brush = new SolidBrush(BackColor))
            {
                e.Graphics.FillRectangle(brush, ClientRectangle);
            }
        }

        public static bool IsLightTheme(string themeMode)
        {
            if (string.Equals(themeMode, "light", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(themeMode, "dark", StringComparison.OrdinalIgnoreCase))
                return false;

            // Resolve "system" (or empty) via Windows personalization registry key
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AppsUseLightTheme");
                        if (val is int intVal) return intVal == 1;
                    }
                }
            }
            catch
            {
                // Fall back to dark if registry cannot be read
            }
            return false;
        }

        public static Color ResolveHostBackgroundColor(string themeMode)
        {
            return IsLightTheme(themeMode)
                ? Color.FromArgb(244, 246, 249)
                : Color.FromArgb(20, 23, 28);
        }

        private void ApplyHostContainerTheme(string themeMode)
        {
            bool isLight = IsLightTheme(themeMode);
            Color bg = ResolveHostBackgroundColor(themeMode);
            Color fg = isLight ? Color.FromArgb(71, 85, 105) : Color.FromArgb(154, 165, 181);
            BackColor = bg;
            if (_statusFallbackLabel != null && !_statusFallbackLabel.IsDisposed)
            {
                _statusFallbackLabel.BackColor = bg;
                _statusFallbackLabel.ForeColor = fg;
            }
            if (_webView != null && !_webView.IsDisposed)
            {
                try { _webView.DefaultBackgroundColor = bg; } catch { }
            }
        }

        private void EnsureWebViewInitStarted()
        {
            if (_webViewInitStarted || IsDisposed) return;
            _webViewInitStarted = true;
            _ = InitializeWebViewAsync();
        }

        public void AttachOperationsEngine(SolidWorksOperationsEngine engine)
        {
            _operationsEngine = engine;
            _operationsEngine?.SetUiInvoker(this);
        }

        public void AttachExtractor(SelectionContextExtractor extractor)
        {
            if (_selectionExtractor != null)
            {
                _selectionExtractor.SelectionChanged -= OnSwSelectionChanged;
                _selectionExtractor.ActiveDocumentChanged -= OnSwActiveDocumentChanged;
            }

            _selectionExtractor = extractor;
            if (_selectionExtractor != null)
            {
                _selectionExtractor.SetUiInvoker(this);
                _selectionExtractor.SelectionChanged += OnSwSelectionChanged;
                _selectionExtractor.ActiveDocumentChanged += OnSwActiveDocumentChanged;
            }
        }

        private void OnSwActiveDocumentChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(OnSwActiveDocumentChanged));
                return;
            }

            PushSelectionSnapshotToUi(automatic: true);

            if (!_uiReady || _isPromptRunning || _settings == null || !_settings.autoSwitchSessionByPart)
            {
                return;
            }

            var snap = _selectionExtractor?.CaptureDocumentIdentity();
            if (snap == null) return;

            string newScopeKey = !string.IsNullOrWhiteSpace(snap.documentPath)
                ? snap.documentPath.Trim().ToLowerInvariant()
                : (snap.documentTitle ?? "").Trim().ToLowerInvariant();

            if (string.IsNullOrEmpty(newScopeKey) || string.Equals(newScopeKey, _lastObservedDocScopeKey, StringComparison.Ordinal))
            {
                return;
            }

            _lastObservedDocScopeKey = newScopeKey;

            // Check if current conversation already belongs to this newly activated part
            var curMeta = _memoryStore.GetConversationMeta(_settings.activeConversationId);
            if (curMeta != null && SessionMemoryStore.IsSameDocumentScope(curMeta.documentPath, curMeta.documentTitle, snap.documentPath, snap.documentTitle))
            {
                return;
            }

            string cwd = !string.IsNullOrWhiteSpace(_settings.workingDirectory)
                ? _settings.workingDirectory
                : (_selectionExtractor?.GetActiveDocumentDirectory() ?? "");

            var partConv = _memoryStore.GetOrCreateConversationForDocument(
                snap.documentPath,
                snap.documentTitle,
                _settings.activeProfileId,
                cwd);

            string convId = JsonHelper.GetString(partConv, "id", "");
            _settings.activeConversationId = convId;
            _settings.Save();

            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "conversation_loaded",
                ["conversation"] = partConv,
                ["memoryState"] = _memoryStore.GetStateSummary(),
                ["isNew"] = false,
                ["switchedByPart"] = snap.documentTitle ?? ""
            });

            if (_acpSession.IsProcessAlive)
            {
                string preferredSid = JsonHelper.GetString(partConv, "acpSessionId", null);
                _ = ConnectOrSwitchAgentSessionAsync(_settings.activeProfileId, preferredSid, convId, false, true);
            }
        }

        private void OnSwSelectionChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(OnSwSelectionChanged));
                return;
            }
            _selectionDebounceTimer.Stop();
            _selectionDebounceTimer.Start();
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                string addinDir = Path.GetDirectoryName(typeof(AcpTaskpaneControl).Assembly.Location);
                string nativeLoaderDir = addinDir;
                if (!File.Exists(Path.Combine(nativeLoaderDir, "WebView2Loader.dll")))
                {
                    string x64Sub = Path.Combine(addinDir, "runtimes", "win-x64", "native");
                    if (Directory.Exists(x64Sub)) nativeLoaderDir = x64Sub;
                }

                try
                {
                    CoreWebView2Environment.SetLoaderDllFolderPath(nativeLoaderDir);
                }
                catch
                {
                    // SetLoaderDllFolderPath may throw if already set once in the AppDomain; safe to ignore
                }

                // Writable userDataFolder in %LOCALAPPDATA% so SLDWORKS.exe under Program Files never hits AccessDenied
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SolidWorksAcpAddin",
                    "WebView2Data");
                Directory.CreateDirectory(userDataFolder);

                // Keep _webView Visible=true so CoreWebView2Controller creates its handle & pre-composites
                // immediately, while keeping opaque #14171c _statusFallbackLabel in front in Z-order until
                // NavigationCompleted fires—eliminating any startup flash or 150x150 region.
                _webView = new WebView2
                {
                    Dock = DockStyle.Fill,
                    Bounds = ClientRectangle,
                    DefaultBackgroundColor = ResolveHostBackgroundColor(_settings?.themeMode)
                };
                Controls.Add(_webView);
                _statusFallbackLabel.BringToFront();

                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await _webView.EnsureCoreWebView2Async(env);

                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += (s, navArgs) =>
                {
                    if (IsDisposed) return;
                    SyncBoundsToNativeParent();
                    _statusFallbackLabel.Visible = false;
                    _webView.BringToFront();
                };

                _webView.NavigateToString(SidebarHtml.GetHtml());
            }
            catch (Exception ex)
            {
                _statusFallbackLabel.Visible = true;
                _statusFallbackLabel.BringToFront();
                _statusFallbackLabel.Text = "WebView2 初始化失败：\r\n" + ex.Message +
                                            "\r\n\r\n请确认已安装 Microsoft Edge WebView2 Runtime。";
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try
            {
                msg = JsonHelper.DeserializeObject(e.WebMessageAsJson);
            }
            catch
            {
                return;
            }

            if (msg == null) return;
            string type = JsonHelper.GetString(msg, "type", "");

            switch (type)
            {
                case "ui_ready":
                {
                    _uiReady = true;
                    var initialSelection = _selectionExtractor?.CaptureAutomaticSelection() ?? new SelectionContextSnapshot();
                    if (_settings.autoConnectLastCli)
                    {
                        _settings.activeProfileId = _settings.GetPreferredAutoConnectProfileId();
                    }

                    string cwd = !string.IsNullOrWhiteSpace(_settings.workingDirectory)
                        ? _settings.workingDirectory
                        : (_selectionExtractor?.GetActiveDocumentDirectory() ?? "");

                    var activeConv = _memoryStore.EnsureInitialOrLoadConversation(
                        _settings.activeConversationId,
                        _settings.activeProfileId,
                        initialSelection.documentTitle,
                        initialSelection.documentPath,
                        cwd);

                    _lastObservedDocScopeKey = !string.IsNullOrWhiteSpace(initialSelection.documentPath)
                        ? initialSelection.documentPath.Trim().ToLowerInvariant()
                        : (initialSelection.documentTitle ?? "").Trim().ToLowerInvariant();

                    _settings.activeConversationId = JsonHelper.GetString(activeConv, "id", "");
                    _settings.Save();

                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "init_state",
                        ["settings"] = _settings.ToDictionary(),
                        ["selection"] = initialSelection.ToDictionary(),
                        ["memoryState"] = _memoryStore.GetStateSummary(),
                        ["activeConversation"] = activeConv,
                        ["willAutoConnect"] = _settings.autoConnectLastCli
                    });

                    _ = RefreshSkillsAsync(cwd);
                    if (_settings.autoConnectLastCli)
                    {
                        string preferredSid = JsonHelper.GetString(activeConv, "acpSessionId", null);
                        _ = ConnectOrSwitchAgentSessionAsync(
                            _settings.activeProfileId,
                            preferredSid,
                            _settings.activeConversationId,
                            forceRestartProcess: false,
                            isAutoConnect: true);
                    }
                    break;
                }

                case "save_settings":
                {
                    var rawSettings = JsonHelper.GetDict(msg, "settings");
                    if (rawSettings != null)
                    {
                        string prevConvId = _settings.activeConversationId;
                        string prevLastCli = _settings.lastConnectedProfileId;
                        string prevModel = _settings.preferredModelValue;
                        string prevThought = _settings.preferredThoughtLevel;
                        string prevMode = _settings.preferredModeId;
                        string prevBusySendMode = _settings.busySendMode;
                        bool prevShowNums = _settings.showTabNumbers;

                        _settings = AddinSettings.FromDictionary(rawSettings);
                        if (string.IsNullOrEmpty(_settings.activeConversationId)) _settings.activeConversationId = prevConvId;
                        if (string.IsNullOrEmpty(_settings.lastConnectedProfileId)) _settings.lastConnectedProfileId = prevLastCli;
                        if (string.IsNullOrEmpty(_settings.preferredModelValue)) _settings.preferredModelValue = prevModel;
                        if (string.IsNullOrEmpty(_settings.preferredThoughtLevel)) _settings.preferredThoughtLevel = prevThought;
                        if (string.IsNullOrEmpty(_settings.preferredModeId)) _settings.preferredModeId = prevMode;
                        if (!rawSettings.ContainsKey("busySendMode")) _settings.busySendMode = AddinSettings.NormalizeBusySendMode(prevBusySendMode);
                        if (!rawSettings.ContainsKey("showTabNumbers")) _settings.showTabNumbers = prevShowNums;

                        _acpSession.SetAutoApprovePermissions(_settings.autoApprovePermissions);
                        ApplyHostContainerTheme(_settings.themeMode);
                        _settings.Save();
                        _ = RefreshSkillsAsync();
                    }
                    break;
                }

                case "request_agent_skills":
                    _ = RefreshSkillsAsync(forceRefresh: true);
                    break;

                case "capture_selection":
                {
                    PushSelectionSnapshotToUi();
                    break;
                }

                case "reselect_entity":
                {
                    string persistRef = JsonHelper.GetString(msg, "persistRef", "");
                    bool ok = _selectionExtractor != null && _selectionExtractor.ReselectByPersistReference(persistRef);
                    if (!ok)
                    {
                        PostErrorToUi("无法在当前活动模型中回选该特征（可能文档已切换或特征已被删除）。");
                    }
                    break;
                }

                case "locate_entity_by_name":
                {
                    string entityToken = JsonHelper.GetString(msg, "name", "");
                    bool zoom = JsonHelper.GetBool(msg, "zoom", true);
                    string matchedSummary = "";
                    bool found = _selectionExtractor != null &&
                                 _selectionExtractor.LocateEntityByToken(entityToken, zoom, out matchedSummary);
                    if (found)
                    {
                        PushSelectionSnapshotToUi();
                    }
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "locate_entity_result",
                        ["ok"] = found,
                        ["query"] = entityToken ?? "",
                        ["matched"] = matchedSummary ?? ""
                    });
                    break;
                }

                case "request_doc_dir":
                {
                    string dir = _selectionExtractor?.GetActiveDocumentDirectory();
                    string target = JsonHelper.GetString(msg, "target", "settings");
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "doc_dir_result",
                        ["dir"] = dir ?? "",
                        ["target"] = target
                    });
                    break;
                }

                case "connect_agent":
                {
                    string profileId = JsonHelper.GetString(msg, "profileId", _settings.activeProfileId);
                    string convId = JsonHelper.GetString(msg, "conversationId", _settings.activeConversationId);
                    string preferredSid = JsonHelper.GetString(msg, "preferredAcpSessionId", null);
                    bool forceRestart = JsonHelper.GetBool(msg, "forceRestart", false);

                    _settings.activeProfileId = profileId;
                    _settings.Save();
                    _ = ConnectOrSwitchAgentSessionAsync(profileId, preferredSid, convId, forceRestart, isAutoConnect: false);
                    break;
                }

                case "disconnect_agent":
                {
                    _acpSession.Disconnect();
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "agent_disconnected",
                        ["reason"] = "已手动断开"
                    });
                    break;
                }

                case "new_conversation":
                {
                    string groupId = JsonHelper.GetString(msg, "groupId", "");
                    var curSel = _selectionExtractor?.CaptureDocumentIdentity();
                    string explicitDocTitle = JsonHelper.GetString(msg, "documentTitle", null);
                    string explicitDocPath = JsonHelper.GetString(msg, "documentPath", null);
                    string docTitle = !string.IsNullOrWhiteSpace(explicitDocTitle) ? explicitDocTitle : (curSel?.documentTitle ?? "");
                    string docPath = !string.IsNullOrWhiteSpace(explicitDocPath) ? explicitDocPath : (curSel?.documentPath ?? "");

                    string cwd = !string.IsNullOrWhiteSpace(_settings.workingDirectory)
                        ? _settings.workingDirectory
                        : (!string.IsNullOrWhiteSpace(docPath) ? Path.GetDirectoryName(docPath) : (_selectionExtractor?.GetActiveDocumentDirectory() ?? ""));

                    var newConv = _memoryStore.CreateConversation(
                        groupId,
                        _settings.activeProfileId,
                        docTitle,
                        docPath,
                        cwd);

                    string newConvId = JsonHelper.GetString(newConv, "id", "");
                    _settings.activeConversationId = newConvId;
                    _settings.Save();

                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "conversation_loaded",
                        ["conversation"] = newConv,
                        ["memoryState"] = _memoryStore.GetStateSummary(),
                        ["isNew"] = true
                    });

                    if (_acpSession.IsProcessAlive || _settings.autoConnectLastCli)
                    {
                        _ = ConnectOrSwitchAgentSessionAsync(
                            _settings.activeProfileId,
                            preferredAcpSessionId: null,
                            conversationId: newConvId,
                            forceRestartProcess: false,
                            isAutoConnect: true);
                    }
                    break;
                }

                case "load_conversation":
                {
                    string convId = JsonHelper.GetString(msg, "conversationId", "");
                    var loaded = _memoryStore.LoadConversation(convId);
                    if (loaded == null)
                    {
                        PostErrorToUi("未找到指定的历史会话记录。");
                        break;
                    }

                    _settings.activeConversationId = convId;
                    _settings.Save();

                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "conversation_loaded",
                        ["conversation"] = loaded,
                        ["memoryState"] = _memoryStore.GetStateSummary(),
                        ["isNew"] = false
                    });

                    if (_acpSession.IsProcessAlive || _settings.autoConnectLastCli)
                    {
                        string preferredSid = JsonHelper.GetString(loaded, "acpSessionId", null);
                        _ = ConnectOrSwitchAgentSessionAsync(
                            _settings.activeProfileId,
                            preferredSid,
                            convId,
                            forceRestartProcess: false,
                            isAutoConnect: true);
                    }
                    break;
                }

                case "save_conversation_snapshot":
                {
                    var convDict = JsonHelper.GetDict(msg, "conversation");
                    if (convDict != null)
                    {
                        var curSel = string.IsNullOrWhiteSpace(JsonHelper.GetString(convDict, "documentTitle", ""))
                            ? _selectionExtractor?.CaptureDocumentIdentity() : null;
                        if (curSel != null && !string.IsNullOrWhiteSpace(curSel.documentTitle) &&
                            string.IsNullOrWhiteSpace(JsonHelper.GetString(convDict, "documentTitle", "")))
                        {
                            convDict["documentTitle"] = curSel.documentTitle;
                            convDict["documentPath"] = curSel.documentPath ?? "";
                        }

                        _memoryStore.SaveConversationSnapshot(convDict);
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "memory_state_updated",
                            ["memoryState"] = _memoryStore.GetStateSummary()
                        });
                    }
                    break;
                }

                case "update_conversation_meta":
                {
                    string convId = JsonHelper.GetString(msg, "conversationId", "");
                    string newTitle = JsonHelper.GetString(msg, "title", null);
                    string newGroupId = msg.ContainsKey("groupId") ? (JsonHelper.GetString(msg, "groupId", "") ?? "") : null;
                    bool? pinned = msg.ContainsKey("pinned") && msg["pinned"] != null
                        ? (bool?)JsonHelper.GetBool(msg, "pinned", false)
                        : null;
                    bool? tabOpen = msg.ContainsKey("tabOpen") && msg["tabOpen"] != null
                        ? (bool?)JsonHelper.GetBool(msg, "tabOpen", true)
                        : null;

                    _memoryStore.UpdateConversationMeta(convId, newTitle, newGroupId, pinned, tabOpen);

                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "memory_state_updated",
                        ["memoryState"] = _memoryStore.GetStateSummary()
                    });
                    break;
                }

                case "close_conversation_tab":
                {
                    string convId = JsonHelper.GetString(msg, "conversationId", "");
                    bool wasActive = string.Equals(convId, _settings.activeConversationId, StringComparison.OrdinalIgnoreCase);
                    _memoryStore.CloseConversationTab(convId);

                    if (wasActive)
                    {
                        ActivateFallbackConversationAfterCloseOrDelete();
                    }
                    else
                    {
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "memory_state_updated",
                            ["memoryState"] = _memoryStore.GetStateSummary()
                        });
                    }
                    break;
                }

                case "delete_conversation":
                {
                    string convId = JsonHelper.GetString(msg, "conversationId", "");
                    bool wasActive = string.Equals(convId, _settings.activeConversationId, StringComparison.OrdinalIgnoreCase);
                    _memoryStore.DeleteConversation(convId);

                    if (wasActive)
                    {
                        ActivateFallbackConversationAfterCloseOrDelete();
                    }
                    else
                    {
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "memory_state_updated",
                            ["memoryState"] = _memoryStore.GetStateSummary()
                        });
                    }
                    break;
                }

                case "upsert_session_group":
                {
                    string gid = JsonHelper.GetString(msg, "id", "");
                    string gname = JsonHelper.GetString(msg, "name", null);
                    string gcolor = JsonHelper.GetString(msg, "color", null);
                    bool? collapsed = msg.ContainsKey("collapsed") && msg["collapsed"] != null
                        ? (bool?)JsonHelper.GetBool(msg, "collapsed", false)
                        : null;
                    string assignConvId = JsonHelper.GetString(msg, "assignConversationId", null);

                    var curSel = _selectionExtractor?.CaptureDocumentIdentity();
                    string docTitle = JsonHelper.GetString(msg, "documentTitle", null) ?? (curSel?.documentTitle ?? "");
                    string docPath = JsonHelper.GetString(msg, "documentPath", null) ?? (curSel?.documentPath ?? "");

                    var saved = _memoryStore.UpsertSessionGroup(gid, gname, gcolor, collapsed, docTitle, docPath, assignConvId);
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "memory_state_updated",
                        ["memoryState"] = _memoryStore.GetStateSummary(),
                        ["selectedGroupId"] = saved?.id ?? ""
                    });
                    break;
                }

                case "ungroup_session_group":
                {
                    string grpId = JsonHelper.GetString(msg, "groupId", "");
                    bool closeTabs = JsonHelper.GetBool(msg, "closeTabs", false);
                    _memoryStore.DeleteOrUngroupSessionGroup(grpId, closeTabs);

                    var activeMeta = _memoryStore.GetConversationMeta(_settings.activeConversationId);
                    if (closeTabs && (activeMeta == null || !activeMeta.tabOpen))
                    {
                        ActivateFallbackConversationAfterCloseOrDelete();
                    }
                    else
                    {
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "memory_state_updated",
                            ["memoryState"] = _memoryStore.GetStateSummary()
                        });
                    }
                    break;
                }

                case "send_prompt":
                {
                    string text = JsonHelper.GetString(msg, "text", "");
                    string convId = JsonHelper.GetString(msg, "conversationId", _settings.activeConversationId);
                    var selDict = JsonHelper.GetDict(msg, "selection");
                    var snapshot = ParseSelectionFromUi(selDict);
                    _ = RunPromptTurnAsync(text, snapshot, convId,
                        JsonHelper.GetList(msg, "mentionedItems"), JsonHelper.GetList(msg, "skillReferences"),
                        JsonHelper.GetList(msg, "webLinks"), JsonHelper.GetList(msg, "images"));
                    break;
                }

                case "set_busy_send_mode":
                {
                    string mode = AddinSettings.NormalizeBusySendMode(JsonHelper.GetString(msg, "mode", "queue"));
                    _settings.busySendMode = mode;
                    _settings.Save();
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "busy_send_mode_updated",
                        ["mode"] = mode
                    });
                    break;
                }

                case "cancel_turn":
                case "cancel_prompt":
                {
                    if (_isPromptRunning && _acpSession.IsConnected)
                    {
                        _acpSession.CancelCurrentTurn();
                    }
                    else
                    {
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "prompt_cancelled",
                            ["cancelled"] = true,
                            ["busy"] = false,
                            ["stopReason"] = "cancelled"
                        });
                    }
                    break;
                }

                case "set_mode":
                {
                    string modeId = JsonHelper.GetString(msg, "modeId", "");
                    if (!string.IsNullOrEmpty(modeId))
                    {
                        _settings.preferredModeId = modeId;
                        _settings.Save();
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _acpSession.SetSessionModeAsync(modeId).ConfigureAwait(false);
                                PostToUi(new Dictionary<string, object>
                                {
                                    ["type"] = "mode_changed",
                                    ["modeId"] = modeId
                                });
                            }
                            catch (Exception ex)
                            {
                                PostErrorToUi("切换模式失败: " + ex.Message);
                            }
                        });
                    }
                    break;
                }

                case "set_model":
                {
                    string modelId = JsonHelper.GetString(msg, "modelId", "");
                    if (!string.IsNullOrEmpty(modelId))
                    {
                        _settings.preferredModelValue = modelId;
                        _settings.Save();
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _acpSession.SetSessionModelAsync(modelId).ConfigureAwait(false);
                                PostToUi(new Dictionary<string, object>
                                {
                                    ["type"] = "model_changed",
                                    ["modelId"] = modelId,
                                    ["configOptions"] = _acpSession.SessionConfigOptions
                                });
                            }
                            catch (Exception ex)
                            {
                                PostErrorToUi("切换模型失败: " + ex.Message);
                            }
                        });
                    }
                    break;
                }

                case "set_config_option":
                {
                    string cfgId = JsonHelper.GetString(msg, "configId", "");
                    string val = JsonHelper.GetString(msg, "value", "");
                    if (!string.IsNullOrEmpty(cfgId) && val != null)
                    {
                        if (string.Equals(cfgId, "model", StringComparison.OrdinalIgnoreCase))
                            _settings.preferredModelValue = val;
                        else if (string.Equals(cfgId, "thought_level", StringComparison.OrdinalIgnoreCase))
                            _settings.preferredThoughtLevel = val;
                        else if (string.Equals(cfgId, "mode", StringComparison.OrdinalIgnoreCase))
                            _settings.preferredModeId = val;
                        _settings.Save();

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var res = await _acpSession.SetSessionConfigOptionAsync(cfgId, val).ConfigureAwait(false);
                                PostToUi(new Dictionary<string, object>
                                {
                                    ["type"] = "config_options_updated",
                                    ["configId"] = cfgId,
                                    ["value"] = val,
                                    ["configOptions"] = JsonHelper.GetList(res, "configOptions") ?? _acpSession.SessionConfigOptions
                                });
                            }
                            catch (Exception ex)
                            {
                                PostErrorToUi("更新会话参数失败: " + ex.Message);
                            }
                        });
                    }
                    break;
                }

                case "resolve_permission":
                {
                    string reqKey = JsonHelper.GetString(msg, "requestKey", "");
                    string optId = JsonHelper.GetString(msg, "optionId", "");
                    bool cancelled = JsonHelper.GetBool(msg, "cancelled", false);
                    _acpSession.ResolvePermissionRequest(reqKey, optId, cancelled);
                    break;
                }

                case "read_clipboard_image":
                {
                    // Some WebView2 versions omit Explorer CF_HDROP files on paste.
                    var paths = new List<string>();
                    try
                    {
                        foreach (string path in Clipboard.GetFileDropList())
                        {
                            if (AllowedImageMimeTypes.TryGetValue(Path.GetExtension(path), out string mime)
                                && mime != "image/svg+xml") paths.Add(path);
                            if (paths.Count >= 6) break;
                        }
                    }
                    catch (ExternalException) { /* Clipboard temporarily unavailable. */ }
                    PostToUi(new Dictionary<string, object> { ["type"] = "clipboard_image_files", ["paths"] = paths });
                    break;
                }
                case "load_local_image":
                {
                    string requestId = JsonHelper.GetString(msg, "requestId", "");
                    string rawPath = JsonHelper.GetString(msg, "path", "");
                    _ = HandleLoadLocalImageAsync(requestId, rawPath);
                    break;
                }

                case "open_local_file":
                {
                    string rawPath = JsonHelper.GetString(msg, "path", "");
                    bool revealInExplorer = JsonHelper.GetBool(msg, "revealInExplorer", false);
                    HandleOpenLocalFile(rawPath, revealInExplorer);
                    break;
                }

                case "open_url":
                {
                    string rawUrl = JsonHelper.GetString(msg, "url", "");
                    HandleOpenUrl(rawUrl);
                    break;
                }

                case "resolve_web_title":
                {
                    string rawUrl = JsonHelper.GetString(msg, "url", "");
                    _ = ResolveWebTitleAsync(rawUrl);
                    break;
                }
            }
        }

        private static readonly System.Net.Http.HttpClient _webTitleClient = CreateWebTitleClient();
        private static readonly System.Text.RegularExpressions.Regex _htmlTitleRegex =
            new System.Text.RegularExpressions.Regex(
                @"<title[^>]*>(.*?)</title>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.Singleline |
                System.Text.RegularExpressions.RegexOptions.Compiled);
        private const int MaxWebTitleBytes = 65536;

        private static System.Net.Http.HttpClient CreateWebTitleClient()
        {
            var client = new System.Net.Http.HttpClient
            {
                Timeout = TimeSpan.FromMilliseconds(2500)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SolidWorksAcpAddin/1.0.6.0");
            return client;
        }

        private static bool TryValidateHttpUrl(string rawUrl, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(rawUrl)) return false;
            if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
            uri = parsed;
            return true;
        }

        private void HandleOpenUrl(string rawUrl)
        {
            if (!TryValidateHttpUrl(rawUrl, out Uri uri)) return;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch
            {
                // Ignore browser launch errors silently to avoid disrupting the taskpane.
            }
        }

        private Task ResolveWebTitleAsync(string rawUrl)
        {
            if (!TryValidateHttpUrl(rawUrl, out Uri uri)) return Task.CompletedTask;
            string originalUrl = rawUrl.Trim();
            return Task.Run(async () =>
            {
                try
                {
                    using (var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, uri))
                    using (var resp = await _webTitleClient.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return;
                        string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                        if (!string.IsNullOrEmpty(mediaType) &&
                            !mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) &&
                            !mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        var buffer = new byte[MaxWebTitleBytes];
                        int totalRead = 0;
                        using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            while (totalRead < MaxWebTitleBytes)
                            {
                                int read = await stream.ReadAsync(buffer, totalRead, MaxWebTitleBytes - totalRead).ConfigureAwait(false);
                                if (read <= 0) break;
                                totalRead += read;
                            }
                        }

                        if (totalRead <= 0) return;
                        System.Text.Encoding enc = System.Text.Encoding.UTF8;
                        string charset = resp.Content.Headers.ContentType?.CharSet;
                        if (!string.IsNullOrWhiteSpace(charset))
                        {
                            try { enc = System.Text.Encoding.GetEncoding(charset.Trim('"', '\'')); } catch { enc = System.Text.Encoding.UTF8; }
                        }

                        string html = enc.GetString(buffer, 0, totalRead);
                        var m = _htmlTitleRegex.Match(html);
                        if (!m.Success) return;

                        string title = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                        title = System.Text.RegularExpressions.Regex.Replace(title ?? "", @"\s+", " ").Trim();
                        if (string.IsNullOrEmpty(title) || IsDisposed) return;

                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "web_title_resolved",
                            ["url"] = originalUrl,
                            ["title"] = title
                        });
                    }
                }
                catch
                {
                    // Offline or slow URL: silently keep offline URL abbreviation.
                }
            });
        }

        private const long MaxLocalImageBytes = 20L * 1024L * 1024L;

        private static readonly Dictionary<string, string> AllowedImageMimeTypes =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [".png"] = "image/png",
                [".jpg"] = "image/jpeg",
                [".jpeg"] = "image/jpeg",
                [".webp"] = "image/webp",
                [".gif"] = "image/gif",
                [".bmp"] = "image/bmp",
                [".svg"] = "image/svg+xml"
            };

        private static readonly HashSet<string> BlockedExecutableExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
                ".wsf", ".wsh", ".msi", ".msp", ".scr", ".com", ".pif", ".reg", ".hta"
            };

        private string NormalizeLocalPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return "";
            string s = rawPath.Trim();
            if (s.StartsWith("attachments/", StringComparison.Ordinal))
            {
                string name = s.Substring("attachments/".Length);
                if (Path.GetFileName(name) != name || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _))
                    return "";
                return Path.Combine(_memoryStore.AttachmentDirectory, name);
            }
            if (s.StartsWith("<") && s.EndsWith(">") && s.Length > 2)
            {
                s = s.Substring(1, s.Length - 2).Trim();
            }

            // Strip query string / fragment before filesystem lookup
            int qIdx = s.IndexOf('?');
            int hIdx = s.IndexOf('#');
            int cutIdx = s.Length;
            if (qIdx >= 0 && qIdx < cutIdx) cutIdx = qIdx;
            if (hIdx >= 0 && hIdx < cutIdx) cutIdx = hIdx;
            if (cutIdx < s.Length) s = s.Substring(0, cutIdx);

            if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                    {
                        string rest = s.Substring("file:///".Length);
                        rest = SafeUnescapeUri(rest);
                        if (rest.Length >= 3 && rest[0] == '/' && char.IsLetter(rest[1]) && rest[2] == ':')
                        {
                            rest = rest.Substring(1);
                        }
                        s = rest.Replace('/', '\\');
                    }
                    else
                    {
                        string rest = s.Substring("file://".Length);
                        rest = SafeUnescapeUri(rest);
                        if (rest.Length >= 2 && char.IsLetter(rest[0]) && rest[1] == ':')
                        {
                            s = rest.Replace('/', '\\');
                        }
                        else
                        {
                            s = "\\\\" + rest.Replace('/', '\\');
                        }
                    }
                }
                catch
                {
                    return "";
                }
            }
            else
            {
                s = SafeUnescapeUri(s).Replace('/', '\\');
            }

            try
            {
                if (!Path.IsPathRooted(s)) return "";
                return Path.GetFullPath(s);
            }
            catch
            {
                return "";
            }
        }

        private static string SafeUnescapeUri(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            try { return Uri.UnescapeDataString(input); }
            catch { return input; }
        }

        private async Task HandleLoadLocalImageAsync(string requestId, string rawPath)
        {
            string resolvedPath = NormalizeLocalPath(rawPath);
            if (string.IsNullOrEmpty(resolvedPath))
            {
                PostLocalImageError(requestId, rawPath, "无效的本地图片路径");
                return;
            }

            string ext = Path.GetExtension(resolvedPath) ?? "";
            if (!AllowedImageMimeTypes.TryGetValue(ext, out string mimeType))
            {
                PostLocalImageError(requestId, rawPath, "不支持的图片格式：" + ext);
                return;
            }

            var result = await Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(resolvedPath))
                    {
                        return new Dictionary<string, object>
                        {
                            ["type"] = "local_image_loaded",
                            ["requestId"] = requestId ?? "",
                            ["path"] = rawPath ?? "",
                            ["resolvedPath"] = resolvedPath,
                            ["ok"] = false,
                            ["error"] = "文件不存在"
                        };
                    }

                    var fi = new FileInfo(resolvedPath);
                    if (fi.Length > MaxLocalImageBytes)
                    {
                        return new Dictionary<string, object>
                        {
                            ["type"] = "local_image_loaded",
                            ["requestId"] = requestId ?? "",
                            ["path"] = rawPath ?? "",
                            ["resolvedPath"] = resolvedPath,
                            ["ok"] = false,
                            ["error"] = string.Format("图片超过 20 MB 限制（{0:F1} MB）", fi.Length / (1024.0 * 1024.0))
                        };
                    }

                    byte[] bytes = File.ReadAllBytes(resolvedPath);
                    string b64 = Convert.ToBase64String(bytes);
                    return new Dictionary<string, object>
                    {
                        ["type"] = "local_image_loaded",
                        ["requestId"] = requestId ?? "",
                        ["path"] = rawPath ?? "",
                        ["resolvedPath"] = resolvedPath,
                        ["ok"] = true,
                        ["dataUrl"] = "data:" + mimeType + ";base64," + b64,
                        ["sizeBytes"] = bytes.Length
                    };
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object>
                    {
                        ["type"] = "local_image_loaded",
                        ["requestId"] = requestId ?? "",
                        ["path"] = rawPath ?? "",
                        ["resolvedPath"] = resolvedPath,
                        ["ok"] = false,
                        ["error"] = "读取图片失败：" + ex.Message
                    };
                }
            }).ConfigureAwait(false);

            PostToUi(result);
        }

        private void PostLocalImageError(string requestId, string rawPath, string error)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "local_image_loaded",
                ["requestId"] = requestId ?? "",
                ["path"] = rawPath ?? "",
                ["ok"] = false,
                ["error"] = error ?? "无法加载图片"
            });
        }

        private void HandleOpenLocalFile(string rawPath, bool revealInExplorer)
        {
            string resolvedPath = NormalizeLocalPath(rawPath);
            if (string.IsNullOrEmpty(resolvedPath))
            {
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "open_local_file_result",
                    ["ok"] = false,
                    ["path"] = rawPath ?? "",
                    ["error"] = "无效的本地文件路径"
                });
                return;
            }

            if (!File.Exists(resolvedPath))
            {
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "open_local_file_result",
                    ["ok"] = false,
                    ["path"] = rawPath ?? "",
                    ["error"] = "文件不存在：" + resolvedPath
                });
                return;
            }

            string ext = Path.GetExtension(resolvedPath) ?? "";
            if (!revealInExplorer && BlockedExecutableExtensions.Contains(ext))
            {
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "open_local_file_result",
                    ["ok"] = false,
                    ["path"] = rawPath ?? "",
                    ["error"] = "出于安全考虑，已阻止直接打开可执行文件：" + ext
                });
                return;
            }

            try
            {
                if (revealInExplorer)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "/select,\"" + resolvedPath + "\"",
                        UseShellExecute = true
                    });
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = resolvedPath,
                        UseShellExecute = true
                    });
                }

                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "open_local_file_result",
                    ["ok"] = true,
                    ["path"] = rawPath ?? "",
                    ["resolvedPath"] = resolvedPath,
                    ["revealed"] = revealInExplorer
                });
            }
            catch (Exception ex)
            {
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "open_local_file_result",
                    ["ok"] = false,
                    ["path"] = rawPath ?? "",
                    ["error"] = "打开文件失败：" + ex.Message
                });
            }
        }

        private async Task RefreshSkillsAsync(string cwd = null, bool forceRefresh = false)
        {
            int version = System.Threading.Interlocked.Increment(ref _skillScanVersion);
            var profile = _settings.GetActiveProfile();
            if (profile == null) return;
            if (cwd == null) cwd = !string.IsNullOrWhiteSpace(_settings.workingDirectory)
                ? _settings.workingDirectory : _selectionExtractor?.GetActiveDocumentDirectory();
            string agent = $"{profile.command} {profile.args} {profile.name}";
            if (_settings.lastConnectedProfileId == profile.id) agent += " " + _acpSession.AgentName;
            var skills = await Task.Run(() => SkillDiscoveryService.DiscoverCached(agent,
                AcpClientSession.ResolveWorkingDirectory(cwd), forceRefresh)).ConfigureAwait(false);
            if (version != System.Threading.Volatile.Read(ref _skillScanVersion) || IsDisposed) return;
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "agent_skills_updated", ["profileId"] = profile.id, ["skills"] = skills
            });
        }

        private async Task ConnectOrSwitchAgentSessionAsync(
            string profileId,
            string preferredAcpSessionId,
            string conversationId,
            bool forceRestartProcess,
            bool isAutoConnect)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(profileId))
                {
                    _settings.activeProfileId = profileId;
                }

                var profile = _settings.GetActiveProfile();
                if (profile == null || string.IsNullOrWhiteSpace(profile.command))
                {
                    if (!isAutoConnect)
                    {
                        PostErrorToUi("当前所选 CLI 配置未填写启动命令，请点击右上角 ⚙ 配置外部 CLI 命令。");
                    }
                    else
                    {
                        PostToUi(new Dictionary<string, object>
                        {
                            ["type"] = "agent_disconnected",
                            ["reason"] = "未配置 CLI 命令"
                        });
                    }
                    return;
                }

                string cwd = _settings.workingDirectory;
                if (string.IsNullOrWhiteSpace(cwd))
                {
                    cwd = _selectionExtractor?.GetActiveDocumentDirectory();
                }

                var mcpServers = AddinSettings.ParseAcpMcpServers(_settings.mcpServersJson);

                var info = await Task.Run(() => _acpSession.ConnectOrSwitchSessionAsync(
                    profile.command,
                    profile.args,
                    profile.env,
                    cwd,
                    mcpServers,
                    _settings.allowClientFsAccess,
                    _settings.autoApprovePermissions,
                    preferredAcpSessionId,
                    forceRestartProcess)).ConfigureAwait(false);

                // Re-apply user's last selected model & thinking level on newly created sessions when supported
                bool wasResumed = JsonHelper.GetBool(info, "resumedNativeSession", false);
                if (!wasResumed && _acpSession.SessionConfigOptions != null && _acpSession.SessionConfigOptions.Count > 0)
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(_settings.preferredModelValue))
                        {
                            var r1 = await _acpSession.SetSessionConfigOptionAsync("model", _settings.preferredModelValue).ConfigureAwait(false);
                            info["configOptions"] = JsonHelper.GetList(r1, "configOptions") ?? _acpSession.SessionConfigOptions;
                        }
                        if (!string.IsNullOrWhiteSpace(_settings.preferredThoughtLevel))
                        {
                            var r2 = await _acpSession.SetSessionConfigOptionAsync("thought_level", _settings.preferredThoughtLevel).ConfigureAwait(false);
                            info["configOptions"] = JsonHelper.GetList(r2, "configOptions") ?? _acpSession.SessionConfigOptions;
                        }
                    }
                    catch
                    {
                        // Ignore if switched to a different CLI whose model/config names differ
                    }
                }

                _settings.lastConnectedProfileId = profile.id;
                _settings.activeProfileId = profile.id;
                _settings.Save();

                string newSid = JsonHelper.GetString(info, "sessionId", "");
                string agentName = JsonHelper.GetString(info, "agentName", profile.name);
                string resolvedCwd = JsonHelper.GetString(info, "cwd", cwd ?? "");

                if (!string.IsNullOrWhiteSpace(conversationId))
                {
                    _memoryStore.UpdateConversationMeta(
                        conversationId,
                        acpSessionId: newSid,
                        profileId: profile.id,
                        agentName: agentName,
                        cwd: resolvedCwd);
                }

                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "agent_connected",
                    ["info"] = info,
                    ["conversationId"] = conversationId ?? "",
                    ["profileId"] = profile.id,
                    ["isAutoConnect"] = isAutoConnect,
                    ["memoryState"] = _memoryStore.GetStateSummary()
                });
                _ = RefreshSkillsAsync(cwd ?? "");
            }
            catch (Exception ex)
            {
                if (isAutoConnect)
                {
                    PostToUi(new Dictionary<string, object>
                    {
                        ["type"] = "agent_disconnected",
                        ["reason"] = "自动重连未成功 (" + ex.Message + ")"
                    });
                }
                else
                {
                    PostErrorToUi("请入外部 ACP CLI 失败：" + ex.Message);
                }
            }
        }

        private void ActivateFallbackConversationAfterCloseOrDelete()
        {
            var curSel = _selectionExtractor?.CaptureDocumentIdentity();
            string docTitle = curSel?.documentTitle ?? "";
            string docPath = curSel?.documentPath ?? "";
            string cwd = !string.IsNullOrWhiteSpace(_settings.workingDirectory)
                ? _settings.workingDirectory
                : (_selectionExtractor?.GetActiveDocumentDirectory() ?? "");

            // Prefer another open tab on the current document; if all tabs on this document were closed, create a fresh New Chat tab!
            Dictionary<string, object> replacement = null;
            var summary = _memoryStore.GetStateSummary();
            var convList = JsonHelper.GetList(summary, "conversations");
            if (convList != null)
            {
                foreach (object item in convList)
                {
                    if (item is IDictionary<string, object> c &&
                        JsonHelper.GetBool(c, "tabOpen", true) &&
                        SessionMemoryStore.IsSameDocumentScope(
                            JsonHelper.GetString(c, "documentPath", ""),
                            JsonHelper.GetString(c, "documentTitle", ""),
                            docPath, docTitle))
                    {
                        replacement = _memoryStore.LoadConversation(JsonHelper.GetString(c, "id", ""));
                        break;
                    }
                }
            }

            if (replacement == null)
            {
                replacement = _memoryStore.CreateConversation("", _settings.activeProfileId, docTitle, docPath, cwd);
            }

            _settings.activeConversationId = JsonHelper.GetString(replacement, "id", "");
            _settings.Save();

            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "conversation_loaded",
                ["conversation"] = replacement,
                ["memoryState"] = _memoryStore.GetStateSummary(),
                ["isNew"] = false
            });

            if (_acpSession.IsProcessAlive)
            {
                string prefSid = JsonHelper.GetString(replacement, "acpSessionId", null);
                _ = ConnectOrSwitchAgentSessionAsync(_settings.activeProfileId, prefSid, _settings.activeConversationId, false, true);
            }
        }

        private async Task RunPromptTurnAsync(string text, SelectionContextSnapshot selectionSnapshot,
            string conversationId, List<object> mentions, List<object> skills,
            List<object> webLinks = null, List<object> images = null)
        {
            _isPromptRunning = true;
            try
            {
                string priorHistoryReplay = _memoryStore.BuildConversationReplayContext(conversationId);

                var res = await Task.Run(() =>
                {
                    var attachments = PromptImage.SaveAll(images, _memoryStore.AttachmentDirectory);
                    return _acpSession.SendPromptAsync(text, selectionSnapshot, priorHistoryReplay,
                        mentions: mentions, skills: skills, webLinks: webLinks, images: attachments);
                }).ConfigureAwait(false);

                string stopReason = JsonHelper.GetString(res, "stopReason", "end_turn");
                bool isCancelled = string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase)
                                   || _acpSession.LastTurnWasCancelled;
                if (isCancelled) stopReason = "cancelled";
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = isCancelled ? "prompt_cancelled" : "prompt_completed",
                    ["stopReason"] = stopReason,
                    ["cancelled"] = isCancelled,
                    ["busy"] = false,
                    ["usage"] = JsonHelper.GetDict(res, "usage"),
                    ["meta"] = JsonHelper.GetDict(res, "_meta")
                });
            }
            catch (OperationCanceledException)
            {
                PostToUi(new Dictionary<string, object>
                {
                    ["type"] = "prompt_cancelled",
                    ["stopReason"] = "cancelled",
                    ["cancelled"] = true,
                    ["busy"] = false
                });
            }
            catch (Exception ex)
            {
                PostErrorToUi("对话请求异常：" + ex.Message);
            }
            finally
            {
                _isPromptRunning = false;
            }
        }

        private static SelectionContextSnapshot ParseSelectionFromUi(Dictionary<string, object> selDict)
        {
            if (selDict == null) return null;
            var rawItems = JsonHelper.GetList(selDict, "selections");
            if (rawItems == null || rawItems.Count == 0) return null;

            var snap = new SelectionContextSnapshot
            {
                capturedAt = JsonHelper.GetString(selDict, "capturedAt", DateTime.Now.ToString("o")),
                documentTitle = JsonHelper.GetString(selDict, "documentTitle", ""),
                documentPath = JsonHelper.GetString(selDict, "documentPath", ""),
                documentType = JsonHelper.GetString(selDict, "documentType", ""),
                activeConfiguration = JsonHelper.GetString(selDict, "activeConfiguration", ""),
                measurement = JsonHelper.GetDict(selDict, "measurement") ?? new Dictionary<string, object>()
            };

            foreach (object raw in rawItems)
            {
                if (raw is IDictionary<string, object> d)
                {
                    var item = new SelectedEntityItem
                    {
                        index = JsonHelper.GetInt(d, "index", 1),
                        kind = JsonHelper.GetString(d, "kind", "Entity"),
                        swSelectType = JsonHelper.GetString(d, "swSelectType", ""),
                        name = JsonHelper.GetString(d, "name", ""),
                        featureTypeName = JsonHelper.GetString(d, "featureTypeName", null),
                        ownerFeatureName = JsonHelper.GetString(d, "ownerFeatureName", null),
                        componentName = JsonHelper.GetString(d, "componentName", null),
                        referencedPath = JsonHelper.GetString(d, "referencedPath", null),
                        persistReferenceBase64 = JsonHelper.GetString(d, "persistRef", null)
                    };

                    if (d.ContainsKey("suppressed") && d["suppressed"] != null)
                    {
                        item.suppressed = JsonHelper.GetBool(d, "suppressed", false);
                    }

                    var parents = JsonHelper.GetList(d, "parentFeatures");
                    if (parents != null)
                    {
                        foreach (object p in parents) if (p != null) item.parentFeatures.Add(Convert.ToString(p));
                    }

                    var children = JsonHelper.GetList(d, "childFeatures");
                    if (children != null)
                    {
                        foreach (object c in children) if (c != null) item.childFeatures.Add(Convert.ToString(c));
                    }

                    var dims = JsonHelper.GetList(d, "dimensions");
                    if (dims != null)
                    {
                        foreach (object dm in dims)
                        {
                            if (dm is IDictionary<string, object> dmDict)
                            {
                                double val = 0, rawSys = 0;
                                if (dmDict.TryGetValue("value", out object vObj) && vObj != null)
                                    double.TryParse(Convert.ToString(vObj), out val);
                                if (dmDict.TryGetValue("rawSystemValue", out object rObj) && rObj != null)
                                    double.TryParse(Convert.ToString(rObj), out rawSys);

                                item.dimensions.Add(new DimensionParamInfo
                                {
                                    fullName = JsonHelper.GetString(dmDict, "name", ""),
                                    value = val,
                                    unit = JsonHelper.GetString(dmDict, "unit", ""),
                                    rawSystemValue = rawSys,
                                    readOnly = JsonHelper.GetBool(dmDict, "readOnly", false)
                                });
                            }
                        }
                    }

                    var geom = JsonHelper.GetDict(d, "geometry");
                    if (geom != null) item.geometry = geom;

                    snap.items.Add(item);
                }
            }

            return snap;
        }

        private void PushSelectionSnapshotToUi(bool automatic = false)
        {
            if (!_uiReady || _selectionExtractor == null) return;
            var snap = automatic ? _selectionExtractor.CaptureAutomaticSelection() : _selectionExtractor.CaptureCurrentSelection();
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "selection_snapshot",
                ["selection"] = snap.ToDictionary()
            });
        }

        private void OnAcpSessionUpdated(Dictionary<string, object> updateParams)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "session_update",
                ["params"] = updateParams
            });
        }

        private void OnAcpPermissionRequested(string requestKey, Dictionary<string, object> permParams)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "permission_request",
                ["requestKey"] = requestKey,
                ["params"] = permParams
            });
        }

        private void OnAcpDiagnosticLogged(string category, string text)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "log",
                ["category"] = category,
                ["text"] = text
            });
        }

        private void OnAcpDisconnected(string reason)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "agent_disconnected",
                ["reason"] = reason
            });
        }

        private void PostErrorToUi(string message)
        {
            PostToUi(new Dictionary<string, object>
            {
                ["type"] = "error",
                ["message"] = message
            });
        }

        private void PostToUi(Dictionary<string, object> payload)
        {
            if (!_uiReady || IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => PostToUi(payload))); }
                catch { }
                return;
            }

            try
            {
                if (_webView?.CoreWebView2 != null)
                {
                    string json = JsonHelper.Serialize(payload);
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
                }
            }
            catch
            {
                // Ignore during shutdown
            }
        }

        public void Shutdown()
        {
            try { _selectionDebounceTimer?.Stop(); } catch { }
            try
            {
                if (_parentResizeWatcher != null && _parentResizeWatcher.Handle != IntPtr.Zero)
                {
                    _parentResizeWatcher.ReleaseHandle();
                }
                _parentResizeWatcher = null;
            }
            catch { }
            try { _acpSession?.Dispose(); } catch { }
            try { _webView?.Dispose(); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Shutdown();
                _selectionDebounceTimer?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
