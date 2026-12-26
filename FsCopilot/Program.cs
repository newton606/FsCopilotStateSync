namespace FsCopilot;

using System.Globalization;
using System.Reflection;
using Connection;
using Microsoft.Extensions.DependencyInjection;
using Network;
using ReactiveUI.Avalonia;
using ReactiveUI.Avalonia.Splat;
using Serilog;
using Serilog.Events;
using Simulation;
using Simulation.Fbw;
using Simulation.Fenix;
using Simulation.FlightPlan;
using Simulation.Gsx;
using Simulation.IniBuilds;
using Simulation.Pmdg;
using Simulation.Scenery;
using ViewModels;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        
        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        var isDebug = args.Any(a => string.Equals(a, "--debug", StringComparison.OrdinalIgnoreCase));
        var version = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            .Split('+')[0] ?? "unknown";

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .WriteTo.File(
                path: "log",
                rollingInterval: RollingInterval.Infinite,
                rollOnFileSizeLimit: false,
                shared: true,
                retainedFileCountLimit: null,
                fileSizeLimitBytes: null,
                outputTemplate: "[{Timestamp:HH:mm:ss.fff}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: isDev || isDebug ? LogEventLevel.Verbose : LogEventLevel.Debug
            )
            .CreateLogger();

        try
        {
            Log.Information("[Application] Loaded {Version} version", version);
            BuildAvaloniaApp(args).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Application] Something went wrong");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp([]);

    public static AppBuilder BuildAvaloniaApp(string[] args)
    {
        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        // var isExperimental = args.Any(a => string.Equals(a, "--experimental", StringComparison.OrdinalIgnoreCase));
        var peerId = Random.String(8);
        var name = Environment.UserName;

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseReactiveUIWithMicrosoftDependencyResolver(
                services =>
                {
                    var simClient = new SimClient(!isDev ? "FS Copilot" : "FS Copilot DEV");
                    services.AddSingleton(simClient);
                    services.AddSingleton<ISimClient>(simClient);
                    services.AddSingleton<SetupViewModel>();
                    services.AddSingleton(new Updater("http://p2p.fscopilot.com:2320"));
                    
                    if (!isDev)
                    {
                        services.AddSingleton<INetwork>(new HybridNetwork("p2p.fscopilot.com", peerId, name));
                        // services.AddSingleton<INetwork>(!isExperimental
                        //     ? new P2PNetwork("p2p.fscopilot.com", peerId, name)
                        //     : new HybridNetwork("p2p.fscopilot.com", peerId, name));
                        services.AddSingleton<MasterSwitch>();
                        services.AddSingleton<Coordinator>();
                        services.AddSingleton(sp => new GsxSyncService(
                            sp.GetRequiredService<ISimClient>(),
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<MasterSwitch>(),
                            peerId,
                            GsxSyncOptions.Default));
                        services.AddSingleton(sp => new GsxProfileSyncService(
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<MasterSwitch>(),
                            sp.GetRequiredService<FlightPlanSyncService>(),
                            peerId));
                        services.AddSingleton(_ => new PmdgOptionsManager());
                        services.AddSingleton<ISimBriefFetcher>(_ => new SimBriefFetcher());
                        services.AddSingleton(sp => new FlightPlanDeployer(sp.GetRequiredService<PmdgOptionsManager>()));
                        services.AddSingleton<FlightPlanSyncService>();
                        services.AddSingleton<ISceneryScanner>(_ => new SceneryScanner());
                        services.AddSingleton(sp => new SceneryCheckService(
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<FlightPlanSyncService>(),
                            sp.GetRequiredService<ISceneryScanner>(),
                            peerId));
                        services.AddSingleton<PmdgAvionicsSyncService>();
                        services.AddSingleton<IniA350SyncService>();
                        services.AddSingleton<FenixA320SyncService>();
                        services.AddSingleton<FbwDualControlService>();
                        services.AddSingleton(_ => new UserSettings());
                        services.AddSingleton(sp => new MainViewModel(
                            peerId,
                            name,
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<SimClient>(),
                            sp.GetRequiredService<MasterSwitch>(),
                            sp.GetRequiredService<Coordinator>(),
                            sp.GetRequiredService<GsxSyncService>(),
                            sp.GetRequiredService<PmdgAvionicsSyncService>(),
                            sp.GetRequiredService<PmdgOptionsManager>(),
                            sp.GetRequiredService<IniA350SyncService>(),
                            sp.GetRequiredService<FenixA320SyncService>(),
                            sp.GetRequiredService<FbwDualControlService>(),
                            sp.GetRequiredService<FlightPlanSyncService>(),
                            sp.GetRequiredService<SceneryCheckService>(),
                            sp.GetRequiredService<Updater>(),
                            sp.GetRequiredService<UserSettings>(),
                            sp.GetRequiredService<GsxProfileSyncService>()
                        ));
                    }
                    else
                    {
                        services.AddSingleton<DevelopViewModel>();
                    }
                },
                null)
            .RegisterReactiveUIViewsFromEntryAssembly()
            .WithInterFont()
            .LogToTrace();
    }
}
