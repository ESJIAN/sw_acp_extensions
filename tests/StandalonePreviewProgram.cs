using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using SolidWorksAcpAddin.Acp;
using SolidWorksAcpAddin.Config;
using SolidWorksAcpAddin.UI;

namespace SolidWorksAcpPreview
{
    internal static class StandalonePreviewProgram
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var settings = AddinSettings.LoadOrDefault();
            var form = new Form
            {
                Text = "SolidWorks ACP 侧边栏独立调试宿主 (无需启动 SW 即可测试外部 CLI)",
                Width = 430,
                Height = 820,
                StartPosition = FormStartPosition.CenterScreen,
                BackColor = AcpTaskpaneControl.ResolveHostBackgroundColor(settings.themeMode)
            };

            var pane = new AcpTaskpaneControl { Dock = DockStyle.Fill };
            form.Controls.Add(pane);
            form.FormClosing += (s, e) => pane.Shutdown();

            Application.Run(form);
        }
    }
}
