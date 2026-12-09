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

        // Gestori globali dei guasti: log e riavvio (in Release, vedi RiavvioApplicazione)
        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Fatal(ev.Exception, "Eccezione non gestita sul thread dell'interfaccia");
            RiavvioApplicazione.Riavvia("eccezione non gestita sul thread dell'interfaccia");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            Log.Fatal(ev.ExceptionObject as Exception, "Eccezione non gestita (IsTerminating={IsTerminating})", ev.IsTerminating);
            RiavvioApplicazione.Riavvia("eccezione non gestita");
        };
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            Log.Error(ev.Exception, "Eccezione non osservata di un Task");
            ev.SetObserved();
        };

        // Avvio dopo un riavvio automatico: aspetta che il processo precedente liberi le risorse
        RiavvioApplicazione.AttendiProcessoPrecedente(e.Args);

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
        RiavvioApplicazione.UscitaRichiesta = true;
        Log.Information("Chiusura CA-AppTotem.");
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
