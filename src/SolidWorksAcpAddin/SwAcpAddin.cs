using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swpublished;
using SolidWorksAcpAddin.SolidWorks;
using SolidWorksAcpAddin.UI;

namespace SolidWorksAcpAddin
{
    [ComVisible(true)]
    [Guid(ADDIN_GUID)]
    [ProgId("SolidWorksAcpAddin.Connect")]
    public class SwAcpAddin : ISwAddin
    {
        public const string ADDIN_GUID = "5A4E9C11-8B37-4F42-A6D5-9E1C7F20B001";
        private const string ADDIN_TITLE = "ACP CLI Agent Sidebar";
        private const string ADDIN_DESC = "基于 Agent Client Protocol (ACP) 将外部 CLI Agent 请入 SolidWorks 侧边栏，支持提交选中特征上下文";

        private ISldWorks _swApp;
        private int _addinCookie;
        private ITaskpaneView _taskpaneView;
        private AcpTaskpaneControl _taskpaneControl;
        private SelectionContextExtractor _selectionExtractor;
        private SolidWorksOperationsEngine _operationsEngine;
        private SolidWorksCommandPipeServer _pipeServer;

        static SwAcpAddin()
        {
            // Ensure dependencies (e.g. Microsoft.Web.WebView2.*.dll) colocated with the add-in DLL
            // resolve cleanly inside the SLDWORKS.exe AppDomain.
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                string addinDir = Path.GetDirectoryName(typeof(SwAcpAddin).Assembly.Location);
                if (string.IsNullOrEmpty(addinDir)) return null;

                string candidate = Path.Combine(addinDir, simpleName + ".dll");
                if (File.Exists(candidate))
                {
                    return Assembly.LoadFrom(candidate);
                }
            }
            catch
            {
                // Ignore
            }
            return null;
        }

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            _swApp = (ISldWorks)ThisSW;
            _addinCookie = Cookie;
            _swApp.SetAddinCallbackInfo2(0, this, _addinCookie);

            _selectionExtractor = new SelectionContextExtractor(_swApp);
            _selectionExtractor.AttachLiveEvents();

            _operationsEngine = new SolidWorksOperationsEngine(_swApp, _selectionExtractor);
            _pipeServer = new SolidWorksCommandPipeServer(_operationsEngine);
            _pipeServer.Start();

            CreateTaskpane();
            return true;
        }

        public bool DisconnectFromSW()
        {
            try
            {
                _pipeServer?.Dispose();
                _pipeServer = null;
                _operationsEngine = null;

                _selectionExtractor?.Dispose();
                _selectionExtractor = null;

                _taskpaneControl?.Shutdown();
                _taskpaneControl?.Dispose();
                _taskpaneControl = null;

                if (_taskpaneView != null)
                {
                    _taskpaneView.DeleteView();
                    Marshal.ReleaseComObject(_taskpaneView);
                    _taskpaneView = null;
                }

                if (_swApp != null)
                {
                    Marshal.ReleaseComObject(_swApp);
                    _swApp = null;
                }
            }
            catch
            {
                // Clean exit
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            return true;
        }

        private void CreateTaskpane()
        {
            string[] iconPaths = EnsureTaskpaneIconsGenerated();

            if (iconPaths != null && iconPaths.Length == 3)
            {
                _taskpaneView = _swApp.CreateTaskpaneView3(iconPaths, ADDIN_TITLE);
            }
            if (_taskpaneView == null)
            {
                string fallbackBmp = EnsureFallbackBmpIcon();
                _taskpaneView = _swApp.CreateTaskpaneView2(fallbackBmp, ADDIN_TITLE);
            }

            if (_taskpaneView == null) return;

            // 1. Prefer native ActiveX hosting via AddControl so SolidWorks manages full-pane sizing,
            //    tab switching paint isolation, and keyboard focus routing automatically.
            _taskpaneControl = _taskpaneView.AddControl(AcpTaskpaneControl.PROG_ID, string.Empty) as AcpTaskpaneControl;

            // 2. Fallback to HWND hosting with native parent resize tracking if ActiveX creation returns null.
            if (_taskpaneControl == null)
            {
                _taskpaneControl = new AcpTaskpaneControl();
                _taskpaneControl.CreateControl();
                _taskpaneView.DisplayWindowFromHandlex64(_taskpaneControl.Handle.ToInt64());
            }

            if (_taskpaneControl != null)
            {
                _taskpaneControl.BindToNativeTaskpaneHost();
                _taskpaneControl.AttachExtractor(_selectionExtractor);
                _taskpaneControl.AttachOperationsEngine(_operationsEngine);
            }
        }

        private static string[] EnsureTaskpaneIconsGenerated()
        {
            try
            {
                string iconDir = Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "SolidWorksAcpAddin",
                    "icons");
                Directory.CreateDirectory(iconDir);

                int[] sizes = { 20, 32, 40 };
                var paths = new string[sizes.Length];
                for (int i = 0; i < sizes.Length; i++)
                {
                    string p = Path.Combine(iconDir, $"acp_icon_{sizes[i]}.png");
                    RenderAcpBadgeIcon(p, sizes[i], ImageFormat.Png);
                    paths[i] = p;
                }
                return paths;
            }
            catch
            {
                return null;
            }
        }

        private static string EnsureFallbackBmpIcon()
        {
            try
            {
                string iconDir = Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "SolidWorksAcpAddin",
                    "icons");
                Directory.CreateDirectory(iconDir);
                string bmpPath = Path.Combine(iconDir, "acp_icon_20.bmp");
                RenderAcpBadgeIcon(bmpPath, 20, ImageFormat.Bmp);
                return bmpPath;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void RenderAcpBadgeIcon(string outputPath, int size, ImageFormat format)
        {
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(format == ImageFormat.Bmp ? Color.FromArgb(30, 41, 59) : Color.Transparent);

                using (var brush = new LinearGradientBrush(
                    new Rectangle(0, 0, size, size),
                    Color.FromArgb(37, 99, 235),
                    Color.FromArgb(14, 165, 233),
                    45f))
                {
                    int pad = Math.Max(1, size / 12);
                    g.FillEllipse(brush, pad, pad, size - pad * 2, size - pad * 2);
                }

                using (var pen = new Pen(Color.White, Math.Max(1.6f, size / 11f))
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                {
                    // Draw a crisp ">_" CLI prompt glyph inside the badge
                    float x1 = size * 0.28f;
                    float y1 = size * 0.34f;
                    float xm = size * 0.48f;
                    float ym = size * 0.50f;
                    float y2 = size * 0.66f;
                    g.DrawLines(pen, new[] { new PointF(x1, y1), new PointF(xm, ym), new PointF(x1, y2) });
                    g.DrawLine(pen, size * 0.54f, y2, size * 0.74f, y2);
                }

                bmp.Save(outputPath, format);
            }
        }

        #region SolidWorks COM Registration

        [ComRegisterFunction]
        public static void RegisterFunction(Type t)
        {
            string keyPath = $@"SOFTWARE\SolidWorks\AddIns\{{{t.GUID.ToString().ToUpperInvariant()}}}";
            using (RegistryKey rk = Registry.LocalMachine.CreateSubKey(keyPath))
            {
                rk?.SetValue(null, 1, RegistryValueKind.DWord);
                rk?.SetValue("Description", ADDIN_DESC, RegistryValueKind.String);
                rk?.SetValue("Title", ADDIN_TITLE, RegistryValueKind.String);
            }

            string startupPath = $@"Software\SolidWorks\AddInsStartup\{{{t.GUID.ToString().ToUpperInvariant()}}}";
            using (RegistryKey rkcu = Registry.CurrentUser.CreateSubKey(startupPath))
            {
                rkcu?.SetValue(null, 1, RegistryValueKind.DWord);
            }

            // Mark AcpTaskpaneControl CLSID as an OLE/ActiveX Control for ITaskpaneView.AddControl
            string ctrlClsidKey = $@"CLSID\{{{typeof(AcpTaskpaneControl).GUID.ToString().ToUpperInvariant()}}}\Control";
            using (RegistryKey rkCtrl = Registry.ClassesRoot.CreateSubKey(ctrlClsidKey))
            {
            }
        }

        [ComUnregisterFunction]
        public static void UnregisterFunction(Type t)
        {
            string keyPath = $@"SOFTWARE\SolidWorks\AddIns\{{{t.GUID.ToString().ToUpperInvariant()}}}";
            Registry.LocalMachine.DeleteSubKeyTree(keyPath, false);

            string startupPath = $@"Software\SolidWorks\AddInsStartup\{{{t.GUID.ToString().ToUpperInvariant()}}}";
            Registry.CurrentUser.DeleteSubKeyTree(startupPath, false);
        }

        #endregion
    }
}
