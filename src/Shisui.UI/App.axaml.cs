using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Shisui.Core.Interfaces;
using Shisui.Core.Services;
using Shisui.UI.ViewModels;
using Shisui.UI.Views;

namespace Shisui.UI;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LoggerBootstrap.Log.Error("UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LoggerBootstrap.Log.Error("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        LoggerBootstrap.Initialize();

        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainViewModel = Services.GetRequiredService<MainWindowViewModel>();
            desktop.MainWindow = new MainWindow
            {
                DataContext = mainViewModel,
            };
            // 計測中の終了 (終了操作・ログオフ・更新再起動) では、計測を中止して試験用ポリシーの削除を待つ (最大 15 秒)。
            // 更新再起動は Exit を経由しないことがあるため、ProcessExit でも行う (何度呼んでもよい)。
            void StopUplinkMeasurement() =>
                mainViewModel.UplinkLimit?.Shutdown(UplinkLimitViewModel.ShutdownWaitTimeout);
            desktop.ShutdownRequested += (_, _) => StopUplinkMeasurement();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopUplinkMeasurement();
            desktop.Exit += (_, _) =>
            {
                StopUplinkMeasurement();
                LoggerBootstrap.Shutdown();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(ServiceCollection services)
    {
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<INetworkMutationGate, NetworkMutationGate>();

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ICommandExecutor, ProcessCommandExecutor>();
            services.AddSingleton<INetworkAdapterService, Core.Services.Windows.WindowsNetworkAdapterService>();
            services.AddSingleton<IDnsConfigurationService, Core.Services.Windows.WindowsDnsConfigurationService>();
            services.AddSingleton<IDohConfigurationService, Core.Services.Windows.WindowsDohConfigurationService>();
            services.AddSingleton<IDotConfigurationService, Core.Services.Windows.WindowsDotConfigurationService>();
            services.AddSingleton<IDnsCacheService, Core.Services.Windows.WindowsDnsCacheService>();
            services.AddSingleton<IDnsClientRepairService, Core.Services.Windows.WindowsDnsClientRepairService>();
            services.AddSingleton<ITcpTuningService, Core.Services.Windows.WindowsTcpTuningService>();
            services.AddSingleton<INetworkMaintenanceService, Core.Services.Windows.WindowsNetworkMaintenanceService>();
            services.AddSingleton<IIpStackResetService, Core.Services.Windows.WindowsIpStackResetService>();
            services.AddSingleton<IDwmResetService, Core.Services.Windows.WindowsDwmResetService>();
            services.AddSingleton<IWinsockCatalogInspector, Core.Services.Windows.WindowsWinsockCatalogInspector>();
            services.AddSingleton<IWinsockResetService, Core.Services.Windows.WindowsWinsockResetService>();
            services.AddSingleton<IWinHttpAutoProxyApi, Core.Services.Windows.WindowsWinHttpAutoProxyApi>();
            services.AddSingleton<IWinHttpCacheService, Core.Services.Windows.WindowsWinHttpCacheService>();
            services.AddSingleton<IDhcpLeaseService, Core.Services.Windows.WindowsDhcpLeaseService>();
            services.AddSingleton<IGhostAdapterService, Core.Services.Windows.WindowsGhostAdapterService>();
            services.AddSingleton<INetworkAdapterNameService, Core.Services.Windows.WindowsNetworkAdapterNameService>();
            services.AddSingleton<ILegacyNetworkDiagnosticsService, Core.Services.Windows.WindowsLegacyNetworkDiagnosticsService>();
            services.AddSingleton<IGamingNetworkProfileService, Core.Services.Windows.WindowsGamingNetworkProfileService>();
            services.AddSingleton<INetworkDiagnosticsService, Core.Services.Windows.WindowsNetworkDiagnosticsService>();
            services.AddSingleton<IUplinkLimitService, Core.Services.Windows.WindowsUplinkLimitService>();
            services.AddSingleton<IUplinkLoadProbe, UplinkLoadProbe>();
            services.AddSingleton<IUplinkMeasurementService, UplinkMeasurementService>();
            services.AddSingleton<TcpTuningViewModel>();
            services.AddSingleton<MaintenanceViewModel>();
            services.AddSingleton<UplinkLimitViewModel>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            // 読み取り専用のアダプタ列挙・ping・traceroute は通常権限で実行し、不要な認証ダイアログを出さない。
            // DNS 設定変更とキャッシュ消去だけが具象型の昇格 executor を直接受け取る。
            services.AddSingleton<ICommandExecutor, ProcessCommandExecutor>();
            services.AddSingleton<Core.Services.MacOS.MacElevatedCommandExecutor>();
            services.AddSingleton<INetworkAdapterService, Core.Services.MacOS.MacNetworkAdapterService>();
            services.AddSingleton<IDnsConfigurationService, Core.Services.MacOS.MacDnsConfigurationService>();
            services.AddSingleton<IDnsCacheService, Core.Services.MacOS.MacDnsCacheService>();
            services.AddSingleton<INetworkDiagnosticsService, Core.Services.MacOS.MacNetworkDiagnosticsService>();
            // BBR2 / TCP グローバル調整・任意実行メンテナンスコマンド・DoH は Windows (netsh) 専用機能のため
            // macOS には登録しない。MainWindowViewModel は TcpTuningViewModel / MaintenanceViewModel が
            // 未登録なら該当タブを表示せず、DnsSettingsViewModel は Windows 専用の DoH・接続名整理サービスが
            // null なら、それぞれの操作 UI を表示しない。
        }
        else
        {
            throw new PlatformNotSupportedException("Shisui は Windows と macOS のみサポートしています。");
        }

        // 自動更新は Windows/macOS 両対応 (Velopack はクロスプラットフォーム)。
        services.AddSingleton(sp => new Services.UpdateService(sp.GetRequiredService<ISettingsService>().Current));
        services.AddSingleton<VersionViewModel>();

        services.AddSingleton<DnsSettingsViewModel>();
        services.AddSingleton<NetworkDiagnosticsViewModel>();
        services.AddSingleton<AutoOptimizationViewModel>();
        services.AddSingleton<MainWindowViewModel>();
    }
}
