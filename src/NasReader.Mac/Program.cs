using NasReader.Server;
using Photino.NET;

namespace NasReader;

static class Program
{
    [STAThread]
    static void Main()
    {
        var app = AppHost.Start();
        var window = new PhotinoWindow()
            .SetTitle("Nas Reader")
            .SetUseOsDefaultSize(false)
            .SetSize(1500, 950)
            .SetMinSize(900, 600)
            .Center()
            .SetDevToolsEnabled(true)
            .SetContextMenuEnabled(false)
            .Load(new Uri(app.Url));
        MacPlatform.Window = window;
        try
        {
            window.WaitForClose();
        }
        finally
        {
            // Send the last pages read before leaving.
            try { Sync.RunAsync().Wait(5000); } catch { }
            app.Stop();
        }
    }
}
