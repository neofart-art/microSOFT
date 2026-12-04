using System.IO;
using System.Windows;

namespace ZimbraInspector;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        var window = new MainWindow();
        if (args is ["--smoke"])
            window.ContentRendered += async (_, _) =>
            {
                try
                {
                    await window.VerifyLayoutAsync();
                    app.Shutdown(0);
                }
                catch (Exception e)
                {
                    if (Environment.GetEnvironmentVariable("ZIMBRA_SMOKE_REPORT") is { Length: > 0 } report)
                        File.WriteAllText(report, e.ToString());
                    app.Shutdown(1);
                }
            };
        return app.Run(window);
    }
}
