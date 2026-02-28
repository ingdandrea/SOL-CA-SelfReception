using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;

namespace CA_Totem.App;

public partial class App : Application
{
    public static ILoggerFactory LoggerFactory { get; private set; } = default!;
    public static IServiceProvider Services { get; private set; } = null!;
    public static IConfiguration Configuration { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1. Configurazione da appsettings.json + override environment-specific
#if DEBUG
        const string env = "Development";
#else
        const string env = "Production";
#endif
        var basePath = AppContext.BaseDirectory;
        Configuration = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json",             optional: false, reloadOnChange: true)
            .AddJsonFile($"appsettings.{env}.json",      optional: true,  reloadOnChange: true)
            .Build();

        // 2. Serilog
        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(Configuration)
            .WriteTo.Debug()
            .CreateLogger();

        LoggerFactory = new SerilogLoggerFactory(Log.Logger);
        Log.Information("Avvio CA-AppTotem.");

        // 3. Dependency Injection
        var services = new ServiceCollection();
        services.AddSingleton(Configuration);
        services.AddLogging(lb => lb.AddSerilog(Log.Logger, dispose: true));
        services.AddSingleton<MainWindow>();

        Services = services.BuildServiceProvider();

        // 4. Mostra MainWindow
        var mainWindow = Services.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("Chiusura CA-AppTotem.");
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
