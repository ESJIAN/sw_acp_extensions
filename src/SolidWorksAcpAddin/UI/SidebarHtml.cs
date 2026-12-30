using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace SolidWorksAcpAddin.UI
{
    /// <summary>
    /// Loads the compiled offline ACP Workbench UI v1.0 single-file HTML bundle
    /// embedded as a manifest resource during build (assembled from UI/web/*).
    /// </summary>
    public static class SidebarHtml
    {
        public const string ResourceName = "SolidWorksAcpAddin.UI.web.sidebar.html";
        private static string _cachedHtml;

        public static string GetHtml()
        {
            if (!string.IsNullOrEmpty(_cachedHtml))
            {
                return _cachedHtml;
            }

            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream(ResourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException(
                        "Missing embedded sidebar resource: " + ResourceName +
                        ". Please rebuild with scripts\\build.ps1.");
                }
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    _cachedHtml = reader.ReadToEnd();
                    return _cachedHtml;
                }
            }
        }

        public static void ClearCache()
        {
            _cachedHtml = null;
        }
    }
}
