using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Baballonia.Activation;
using Baballonia.Contracts;
using Baballonia.Factories;
using Baballonia.Helpers;
using Baballonia.Models;
using Baballonia.Services;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Platforms;
using Baballonia.ViewModels;
using Baballonia.ViewModels.SplitViewPane;
using Baballonia.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Baballonia;

public partial class App : Application
{
    private IHost? _host;
    private bool IsTeardDown = false;
    private static Action<IServiceCollection> ConfigurePlatformServices { get; set; }
    private static Action<IServiceCollection>? _platformSpecifficServices;

    public static void RegisterRequiredPlatformServices<TOverlay, TDeviceEnumerator, TPlatformConnector>()
        where TOverlay : class, IVROverlay
        where TDeviceEnumerator : class, IDeviceEnumerator
        where TPlatformConnector : class, IPlatformConnector
    {
        ConfigurePlatformServices = services =>
        {
            services.AddSingleton<IVROverlay, TOverlay>();
            services.AddSingleton<IDeviceEnumerator, TDeviceEnumerator>();
            services.AddSingleton<IPlatformConnector, TPlatformConnector>();
        };
    }

    public static void RegisterPlatformSpecificServices(Action<IServiceCollection> configure)
    {
        _platformSpecifficServices = configure;
    }

    public override void Initialize()
    {
        // Camera opening no longer depends on a model being loaded first.
        Environment.SetEnvironmentVariable("OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS", "0");
        Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "1");
        Environment.SetEnvironmentVariable("OPENCV_FOR_THREADS_NUM", "1");
        try { OpenCvSharp.Cv2.SetNumThreads(1); } catch { }

        if (ConfigurePlatformServices == null)
            throw new ApplicationException("No platform services were provided provided");

        AvaloniaXamlLoader.Load(this);

        // https://github.com/benaclejames/VRCFaceTracking/blob/51405d57cbbd46c92ff176d5211d043ed875ad42/VRCFaceTracking/App.xaml.cs#L61C9-L71C10
        // Check for a "reset" file in the root of the app directory.
        // If one is found, wipe all files from inside it and delete the file.
        var resetFile = Path.Combine(Utils.PersistentDataDirectory, "reset");
        if (!File.Exists(resetFile)) return;

        // Delete everything including files and folders in Utils.PersistentDataDirectory
        foreach (var file in Directory.EnumerateFiles(Utils.PersistentDataDirectory, "*",
                     SearchOption.AllDirectories))
        {
            File.Delete(file);
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var locator = new ViewLocator();
        DataTemplates.Add(locator);

        var hostBuilder = new HostBuilder().ConfigureServices((_, services) =>
        {
            services.AddLogging(logging =>
            {
                logging.ClearProviders();
                logging.SetMinimumLevel(LogFileLogger.GetMinimumLogLevel());
#if DEBUG
                logging.AddDebug();
                logging.AddConsole();
#endif
                logging.AddProvider(new OutputLogProvider(Dispatcher.UIThread));
                logging.AddProvider(new LogFileProvider());
            });

            // Default Activation Handler
            services.AddTransient<ActivationHandler, DefaultActivationHandler>();
            services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);

            services.AddSingleton<ILocalSettingsService, LocalSettingsService>();
            services.AddSingleton<IThemeSelectorService, ThemeSelectorService>();
            services.AddSingleton<ILanguageSelectorService, LanguageSelectorService>();

            services.AddSingleton<IActivationService, ActivationService>();
            services.AddSingleton<IDispatcherService, DispatcherService>();
            services.AddSingleton<ProcessingLoopService>();

            services.AddSingleton<InferenceFactory>();
            services.AddSingleton<FaceProcessingPipeline>();
            services.AddSingleton<FacePipelineManager>();
            services.AddSingleton<IFacePipelineEventBus, FacePipelineEventBus>();
            services.AddSingleton<EyeProcessingPipeline>();
            services.AddSingleton<EyePipelineManager>();
            services.AddSingleton<IEyePipelineEventBus, EyePipelineEventBus>();
            services.AddSingleton<SingleCameraSourceFactory>();
            services.AddSingleton<FirmwareSessionFactory>();

            // Core Services
            services.AddTransient<IIdentityService, IdentityService>();
            services.AddTransient<IFileService, FileService>();
            services.AddSingleton<IOscTarget, OscTarget>();
            services.AddSingleton<OscRecvService>();
            services.AddSingleton<VrcftModuleSendService>();
            services.AddSingleton<DfrSendService>();
            services.AddSingleton<VrchatSendService>();
            services.AddSingleton<INativeVrcftService, UnsupportedNativeVrcftService>();
            services.AddSingleton<ParameterSenderService>();
            services.AddTransient<GithubService>();
            services.AddTransient<DataUploaderService>();
            services.AddSingleton<ICommandSenderFactory, CommandSenderFactory>();
            services.AddTransient<FirmwareService>();
            services.AddSingleton<IMainService, MainStandalone>();
            services.AddSingleton<ICalibrationService, CalibrationService>();
            services.AddSingleton<DropOverlayService>();

            services.AddSingleton<MainViewModel>();
            services.AddSingleton<MainWindow>();

            services.AddTransient<HomePageViewModel>();
            services.AddTransient<HomePageView>();
            services.AddTransient<CalibrationViewModel>();
            services.AddTransient<CalibrationView>();
            services.AddTransient<OutputPageViewModel>();
            services.AddTransient<OutputPageView>();
            services.AddTransient<AppSettingsViewModel>();
            services.AddTransient<AppSettingsView>();
            services.AddTransient<AboutPageViewModel>();
            services.AddTransient<AboutPageView>();

            if (Utils.IsSupportedDesktopOS)
            {
                services.AddSingleton<ICommandSender, SerialCommandSender>();
                services.AddSingleton<OpenVRService>();
                services.AddTransient<VrcViewModel>();
                services.AddTransient<VrcView>();
                services.AddTransient<FirmwareViewModel>();
                services.AddTransient<FirmwareView>();
                services.AddTransient<OnboardingViewModel>();
                services.AddTransient<OnboardingView>();
            }

            ConfigurePlatformServices.Invoke(services);
            _platformSpecifficServices?.Invoke(services);

            services.AddHostedService(provider => provider.GetService<OscRecvService>()!);
            services.AddHostedService(provider => provider.GetService<ParameterSenderService>()!);
            if (Utils.IsSupportedDesktopOS)
            {
                services.AddSingleton<ExternalModuleInitializer>();
                services.AddHostedService(provider => provider.GetRequiredService<ExternalModuleInitializer>());
            }

            // Configuration
            IConfiguration config = new ConfigurationBuilder()
                .AddJsonFile(LocalSettingsService.DefaultLocalSettingsFile, optional: true)
                .Build();
            services.Configure<LocalSettingsOptions>(config);
        });

        if (Utils.IsSupportedDesktopOS)
        {
            EyePipelineManager.MigrateLegacyCalibrationFiles();

            var settingsLocation = Path.Combine(
                Utils.PersistentDataDirectory,
                LocalSettingsService.DefaultApplicationDataFolder,
                LocalSettingsService.DefaultLocalSettingsFile);
            if (!File.Exists(settingsLocation) && !File.Exists(settingsLocation + ".bak"))
            {
                // Create the settings file if it doesn't exist and copy the default settings file
                var defaultSettings =
                    Path.Combine(AppContext.BaseDirectory, LocalSettingsService.DefaultLocalSettingsFile);
                Directory.CreateDirectory(Path.GetDirectoryName(settingsLocation)!);
                File.Copy(defaultSettings, settingsLocation);
                if (!OperatingSystem.IsWindows())
                {
                    // Make file read-write if not on Windows as the source file might be in read-only.
                    File.SetUnixFileMode(
                        settingsLocation,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | File.GetUnixFileMode(settingsLocation));
                }
            }
        }
        else // extract default models for mobile
        {
            string[] models = ["eyeModel.onnx", "faceModel.onnx"];
            foreach (var model in models)
            {
                string modelPath = Path.Combine(AppContext.BaseDirectory, model);
                Utils.ExtractEmbeddedResource(
                    Assembly.GetExecutingAssembly(),
                    Assembly.GetExecutingAssembly().GetManifestResourceNames().First(x => x.Contains(model)),
                    modelPath,
                    overwrite: false);
            }
        }

        _host = hostBuilder.Build();
        Ioc.Default.ConfigureServices(_host.Services);

        // Initialize settings and calibration profiles before cameras/UI start
        var localSettings = Ioc.Default.GetService<ILocalSettingsService>();
        _ = Ioc.Default.GetService<ICalibrationService>();

        Assembly assembly = Assembly.GetExecutingAssembly();
        string version = Utils.GetAppVersion(assembly);
        var logger = Ioc.Default.GetService<ILogger<MainWindow>>();
        logger?.LogInformation("Baballonia version {Version} starting...", version);

        Task.Run(async () => await _host.StartAsync());

        var activation = Ioc.Default.GetRequiredService<IActivationService>();
        Task.Run(() => activation.Activate(null!));

        var vm = Ioc.Default.GetRequiredService<MainViewModel>();
        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                var languageService = Ioc.Default.GetRequiredService<ILanguageSelectorService>();
                InitTray();
                languageService.OnLanguageUpdated += () => { Dispatcher.UIThread.Post(RefreshTrayStrings); };
                desktop.MainWindow = new MainWindow(vm);
                desktop.MainWindow.Loaded += (_, _) => { desktop.MainWindow.ShowOnboardingIfNeeded(); };
                if (OperatingSystem.IsLinux())
                {
                    // ConsoleLifetime consumes these signals, but Avalonia owns the main loop.
                    // Handle the signals directly so a hosted service fault cannot close the UI.
                    void RequestShutdown(PosixSignalContext context)
                    {
                        context.Cancel = true;
                        Dispatcher.UIThread.Post(() => desktop.Shutdown());
                    }

                    var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, RequestShutdown);
                    var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, RequestShutdown);
                    var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, RequestShutdown);
                    desktop.Exit += (_, _) =>
                    {
                        terminate.Dispose();
                        interrupt.Dispose();
                        quit.Dispose();
                    };
                }
                desktop.Exit += (s, e) =>
                {
                    OnShutdown(s, e);
                    _host.Dispose();
                };
                desktop.ShutdownRequested += OnShutdown;
                break;
            case ISingleViewApplicationLifetime singleViewPlatform:
                singleViewPlatform.MainView = new MainView { DataContext = vm };
                break;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnShutdown(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime) return;
        if (IsTeardDown) return;

        var mainService = Ioc.Default.GetService<IMainService>();
        var settings = Ioc.Default.GetService<ILocalSettingsService>();
        (Ioc.Default.GetService<ICalibrationService>() as CalibrationService)?.FlushPendingSettings();
        settings?.ForceSave();

        mainService?.Teardown();
        IsTeardDown = true;
    }
}
