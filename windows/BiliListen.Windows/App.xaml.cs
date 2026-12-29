using System.Windows;
using System.Windows.Threading;

namespace BiliListen.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(
        object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = ErrorLog.Write(e.Exception);
        MessageBox.Show(
            $"程序遇到未处理错误：{e.Exception.Message}\n\n错误详情已保存到：\n{logPath}",
            "B站桌面字幕错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
