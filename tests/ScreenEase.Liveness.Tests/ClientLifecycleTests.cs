using System.Reflection;
using Avalonia.Threading;
using MyPowerTools.Abstractions;
using ScreenEase.MyPowerTools;
using ScreenEase.Surface.Services;
using ScreenEase.Surface.ViewModels;

namespace ScreenEase.Liveness.Tests;

public class ClientLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_can_leave_discovery_even_when_service_manager_ignores_cancellation(bool surface)
    {
        var units = DispatchProxy.Create<IServiceUnitClient, HungDiscovery>();
        using var cts = new CancellationTokenSource();
        Task pending = surface
            ? new ShellCommandExecutionService(units).GetSettingsAsync(cts.Token)
            : new ScreenEaseServicePipeClient(units).GetSettingsAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    public class HungDiscovery : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "ListAsync")
                return new ValueTask<IReadOnlyList<ServiceUnitSnapshot>>(new TaskCompletionSource<IReadOnlyList<ServiceUnitSnapshot>>().Task);
            throw new InvalidOperationException(method.Name);
        }
    }

    [Fact]
    public async Task Overlay_worker_wakes_for_display_messages_and_work_then_releases_its_window()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var overlay = new ScreenEaseWindowsOverlayService();
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await overlay.WatchDisplaysAsync(() => changed.TrySetResult(), deadline.Token);
        var window = (nint)typeof(ScreenEaseWindowsOverlayService).GetField("_notificationWindow",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlay)!;
        Assert.True(PostMessage(window, 0x007E, 0, 0));
        await changed.Task.WaitAsync(deadline.Token);
        await overlay.HideAsync(deadline.Token);
        overlay.Dispose();
        Assert.False(IsWindow(window));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [Fact]
    public void Unattached_detached_and_disposed_views_own_no_running_timer()
    {
        var snapshot = new ScreenEaseSnapshot("", [], [], [], new(true, true, "ready", ""),
            new(false, false, 25, 5, 15, 4), ScreenEasePlan.Empty, [], 1);
        using var vm = new ScreenEaseViewModel(snapshot);
        var timer = (DispatcherTimer)typeof(ScreenEaseViewModel).GetField("_timer",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        Assert.False(timer.IsEnabled);
        vm.ResumeView();
        Assert.True(timer.IsEnabled);
        vm.SuspendView();
        Assert.False(timer.IsEnabled);
        vm.ResumeView();
        Assert.True(timer.IsEnabled);
        vm.Dispose();
        vm.ResumeView();
        Assert.False(timer.IsEnabled);
    }
}
