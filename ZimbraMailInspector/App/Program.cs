using System.Windows;
using System.Windows.Threading;

namespace ZimbraInspector;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        var window = new MainWindow();
        if (args is ["--smoke"])
            window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                new Action(() => app.Shutdown(0)));
        return app.Run(window);
    }
}
