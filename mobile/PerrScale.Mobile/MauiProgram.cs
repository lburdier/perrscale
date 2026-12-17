using SkiaSharp.Views.Maui.Controls.Hosting;

namespace PerrScale.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder()
        .UseMauiApp<App>()
        .UseSkiaSharp()
        .ConfigureFonts(fonts =>
        {
            // Les polices de lburdier.fr, comme sur PC.
            fonts.AddFont("Archivo-SemiBold.ttf", "Display");
            fonts.AddFont("InstrumentSans-Regular.ttf", "Body");
            fonts.AddFont("InstrumentSans-Medium.ttf", "BodyMedium");
            fonts.AddFont("InstrumentSans-SemiBold.ttf", "BodySemiBold");
        })
        .Build();
}
