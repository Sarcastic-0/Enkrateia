using System.IO;
using System.Windows;

namespace Enkrateia.BlockedStub;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // When invoked via IFEO Debugger, Windows passes the original target path in e.Args[0].
        string targetExe = e.Args.Length > 0
            ? Path.GetFileName(e.Args[0])
            : "Restricted Application";

        var window = new BlockedWindow(targetExe);
        MainWindow = window;
        window.Show();
    }
}
