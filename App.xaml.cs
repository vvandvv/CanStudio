using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace CanStudio
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += App_DispatcherUnhandledException;
        }

        /// <summary>兜底：把异常写进 crash.log 并提示，不让窗口直接消失。</summary>
        private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "crash.log");
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + e.Exception + Environment.NewLine);
            }
            catch
            {
            }

            MessageBox.Show("操作失败：" + e.Exception.Message + "\n详细信息已写入 crash.log",
                "CanStudio", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }
    }
}
