using System.Globalization;
using Avalonia;

namespace FMOpenEditor.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        UseEnglishCulture();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static void UseEnglishCulture()
    {
        var english = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = english;
        CultureInfo.DefaultThreadCurrentUICulture = english;
        CultureInfo.CurrentCulture = english;
        CultureInfo.CurrentUICulture = english;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
