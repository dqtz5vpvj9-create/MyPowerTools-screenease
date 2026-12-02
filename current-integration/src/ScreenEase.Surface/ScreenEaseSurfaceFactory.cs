using System.IO;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using MyPowerTools.AvaloniaSdk;
using MyPowerTools.Abstractions;
using ScreenEase.Surface.Services;
using ScreenEase.Surface.ViewModels;
using ScreenEase.Surface.Views;

namespace ScreenEase.Surface;

/// <summary>
/// Dotnet-surface factory for the ScreenEase tool. Loaded by the Shell's DotnetSurfaceLoader
/// from this assembly via the route's <c>assembly</c>+<c>type</c> manifest fields. Builds the
/// ScreenEaseViewModel with callbacks wired through <see cref="MptAvaloniaSurfaceContext"/> so the
/// tool operates independently of the Shell controller.
/// </summary>
public sealed class ScreenEaseSurfaceFactory : IMptAvaloniaSurfaceFactory
{
    public Control CreateSurface(MptAvaloniaSurfaceContext context)
    {
        var host = new RouteHost
        {
            Content = CreateLoadingView()
        };

        _ = PopulateAsync(host, context);
        return host;
    }

    private static async Task PopulateAsync(RouteHost host, MptAvaloniaSurfaceContext context)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(host.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var view = await CreateLoadedSurfaceAsync(context, deadline.Token, host.Token, () => PopulateAsync(host, context));
            if (host.Token.IsCancellationRequested)
                (view.DataContext as IDisposable)?.Dispose();
            else
            {
                if (host.Content is UserControl previous) (previous.DataContext as IDisposable)?.Dispose();
                host.Content = view;
            }
        }
        catch (OperationCanceledException) when (host.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (host.Token.IsCancellationRequested) return;
            if (host.Content is UserControl previous) (previous.DataContext as IDisposable)?.Dispose();
            host.Content = CreateFailureView(host, context,
                deadline.IsCancellationRequested ? "连接 ScreenEase 服务超时，请重试。" : "请确认工具服务已启用，然后重试。",
                ex.Message);
            Info(context, $"ScreenEase failed to load: {ex.Message}");
        }
    }

    private static async Task<UserControl> CreateLoadedSurfaceAsync(MptAvaloniaSurfaceContext context, CancellationToken cancellationToken, CancellationToken routeToken, Func<Task> refresh)
    {
        var tools = new ScreenEaseToolService(context.ServiceUnits);

        var snapshot = await tools.LoadAsync(cancellationToken, includeActivity: false).WaitAsync(cancellationToken);
        var settingsRevision = snapshot.SettingsRevision;

        ScreenEaseViewModel viewModel = null!;
        viewModel = new ScreenEaseViewModel(
            snapshot,
            context.RouteId,
            browseAllTools: () => context.NavigateAsync("", "", null),
            refresh: refresh,
            saveProfile: async profile =>
            {
                await tools.SaveProfileAsync(profile, routeToken);
                Info(context, $"Saved ScreenEase profile '{profile.Name}'.");
            },
            apply: async (profileId, displayId, hardwareWrite) =>
            {
                await tools.ApplyProfileAsync(profileId, displayId, hardwareWrite, routeToken);
                Info(context, $"Applied ScreenEase profile '{profileId}'.");
            },
            applyManual: async (colorTemperatureKelvin, brightnessPercent, hardwareWrite) =>
            {
                await tools.ApplyManualAsync(colorTemperatureKelvin, brightnessPercent, "all", hardwareWrite, routeToken);
                Info(context, $"Applied ScreenEase manual values: {colorTemperatureKelvin} K / {brightnessPercent}%.");
            },
            disableEffect: async () =>
            {
                var disabled = await tools.DisableEffectAsync(routeToken);
                Info(context, disabled.DisplayResetSucceeded
                    ? "ScreenEase eye care disabled."
                    : $"ScreenEase eye care disabled; display reset warning: {disabled.DisplayResetMessage}");
                return disabled;
            },
            saveReminder: async reminder =>
            {
                settingsRevision = await tools.SaveReminderAsync(settingsRevision, reminder, routeToken);
                Info(context, "ScreenEase reminder settings saved.");
            },
            saveSchedule: async schedule =>
            {
                var effect = await tools.ConfigureScheduleAsync(schedule, routeToken);
                Info(context, "ScreenEase day and night schedule saved.");
                return effect;
            },
            loadReminderState: () => tools.LoadReminderStateAsync(routeToken),
            startReminder: () => tools.StartReminderAsync(routeToken),
            pauseReminder: () => tools.PauseReminderAsync(routeToken),
            resumeReminder: () => tools.ResumeReminderAsync(routeToken),
            resetReminder: () => tools.ResetReminderAsync(routeToken),
            saveAdvanced: async advanced =>
            {
                var saved = await tools.SaveAdvancedAsync(settingsRevision, advanced, routeToken);
                settingsRevision = saved.SettingsRevision;
                Info(context, "ScreenEase transition settings saved.");
                return saved;
            },
            saveOverlay: async overlay =>
            {
                var result = await tools.ConfigureOverlayAsync(overlay, routeToken);
                Info(context, result.Runtime.Message);
                return result;
            },
            importLegacy: async path =>
            {
                var imported = await tools.ImportLegacyAsync(path, routeToken);
                settingsRevision = imported.SettingsRevision;
                Info(context, $"Imported ScreenEase settings from '{Path.GetFileName(path)}'.");
                return imported;
            },
            openHotkeySettings: () => context.OpenShortcutSettingsAsync?.Invoke(context.ToolId) ?? context.NavigateAsync("", "", null));

        // Fold the ScreenEase.Service unit status (if a ServiceManager is supervising it) into the
        // existing diagnostics/title area. Falls back gracefully to null when no ServiceManager runs.
        _ = LoadServiceStatusAsync(viewModel, tools, routeToken);

        Info(context, $"ScreenEase loaded: {viewModel.DisplayCountText}, {viewModel.ProfileCountText}.");
        return new ScreenEaseView { DataContext = viewModel };
    }

    private static async Task LoadServiceStatusAsync(ScreenEaseViewModel viewModel, ScreenEaseToolService tools,
        CancellationToken routeToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(routeToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var status = await tools.LoadServiceUnitStatusAsync(deadline.Token).WaitAsync(deadline.Token);
            if (!routeToken.IsCancellationRequested) viewModel.ServiceUnitStatus = status;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }

    private static Control CreateLoadingView() =>
        new Border
        {
            Padding = new Avalonia.Thickness(32),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "ScreenEase", FontSize = 30, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                    new TextBlock { Text = "正在连接 ScreenEase Service…" },
                    new ProgressBar { IsIndeterminate = true, Width = 240, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left }
                }
            }
        };

    private static Control CreateFailureView(
        RouteHost host,
        MptAvaloniaSurfaceContext context,
        string message,
        string details)
    {
        var retry = new Button { Content = "重试", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        retry.Click += (_, _) =>
        {
            host.Content = CreateLoadingView();
            _ = PopulateAsync(host, context);
        };

        return new Border
        {
            Padding = new Avalonia.Thickness(32),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "ScreenEase 暂时无法连接", FontSize = 26, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                    new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    retry,
                    new Expander
                    {
                        Header = "技术详情",
                        Content = new TextBlock { Text = details, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
                    }
                }
            }
        };
    }

    private sealed class RouteHost : ContentControl, IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();
        public CancellationToken Token { get; }

        public RouteHost() => Token = _lifetime.Token;

        public void Dispose()
        {
            if (Token.IsCancellationRequested) return;
            _lifetime.Cancel();
            if (Content is UserControl view) (view.DataContext as IDisposable)?.Dispose();
            _lifetime.Dispose();
        }
    }

    private static void Info(MptAvaloniaSurfaceContext context, string message)
    {
        context.Log(new MptSurfaceLogEntry("info", message, DateTimeOffset.Now));
    }

}
