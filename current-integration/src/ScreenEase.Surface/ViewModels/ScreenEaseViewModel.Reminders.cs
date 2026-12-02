using System.Globalization;
using ScreenEase.Surface.Services;

using MyPowerTools.AvaloniaSdk;
namespace ScreenEase.Surface.ViewModels;

public sealed partial class ScreenEaseViewModel
{
    private async Task SaveReminderAsync()
    {
        if (!TryBuildReminder(out var reminder))
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            await _saveReminder(reminder).ConfigureAwait(true);
            LoadReminderState(await _loadReminderState().ConfigureAwait(true));
            ReminderMessage = "提醒设置已保存。";
        }).ConfigureAwait(true);
    }

    private async Task SaveScheduleAsync()
    {
        if (!TryBuildSchedule(out var schedule))
        {
            return;
        }

        await RunBusyAsync(async () =>
        {
            var effect = await _saveSchedule(schedule).ConfigureAwait(true);
            SetActualEffect(effect.ColorTemperatureKelvin, effect.BrightnessPercent);
            EyeCareEnabled = effect.Enabled;
            OperationMessage = "日夜值与自动切换时间已保存。";
        }).ConfigureAwait(true);
    }

    private async Task StartReminderAsync()
    {
        if (!TryBuildReminder(out var reminder))
        {
            return;
        }

        await RunTimerActionAsync(async () =>
        {
            reminder = reminder with { Enabled = true };
            await _saveReminder(reminder).ConfigureAwait(true);
            ReminderEnabled = true;
            return await _startReminder().ConfigureAwait(true);
        }, "本轮专注已开始。").ConfigureAwait(true);
    }

    private Task PauseReminderAsync()
    {
        return RunTimerActionAsync(_pauseReminder, "计时已暂停。");
    }

    private Task ResumeReminderAsync()
    {
        return RunTimerActionAsync(_resumeReminder, "计时已继续。");
    }

    private Task ResetReminderAsync()
    {
        return RunTimerActionAsync(_resetReminder, "计时已重置。");
    }

    private async Task RunTimerActionAsync(
        Func<Task<ScreenEaseReminderState>> action,
        string message)
    {
        await RunBusyAsync(async () =>
        {
            LoadReminderState(await action().ConfigureAwait(true));
            ReminderMessage = message;
        }).ConfigureAwait(true);
    }

    private DateTimeOffset? _refreshedExpiredEndsAt;

    private async Task TickReminderAsync()
    {
        if (_timerRefreshActive)
        {
            return;
        }

        if (_reminderState.Phase == "paused")
        {
            _remainingSeconds = Math.Max(0, _reminderState.PausedRemainingSeconds ?? _remainingSeconds);
            OnPropertyChanged(nameof(RemainingText));
            return;
        }

        if (_reminderState.EndsAt is null || _reminderState.Phase == "stopped")
        {
            return;
        }

        var endsAt = _reminderState.EndsAt.Value;
        _remainingSeconds = Math.Max(
            0,
            (int)Math.Clamp(Math.Ceiling((endsAt - DateTimeOffset.UtcNow).TotalSeconds), 0, int.MaxValue));
        OnPropertyChanged(nameof(RemainingText));
        if (_remainingSeconds > 0)
        {
            _refreshedExpiredEndsAt = null;
            return;
        }

        if (_refreshedExpiredEndsAt == endsAt)
        {
            return;
        }

        _refreshedExpiredEndsAt = endsAt;
        _timerRefreshActive = true;
        try
        {
            var updated = await _loadReminderState().ConfigureAwait(true);
            if (_reminderState.EndsAt == endsAt && Volatile.Read(ref _disposed) == 0)
                LoadReminderState(updated);
        }
        catch (Exception)
        {
            ReminderMessage = "计时状态暂时无法刷新。";
        }
        finally
        {
            _timerRefreshActive = false;
        }
    }

    private void LoadReminderState(ScreenEaseReminderState state)
    {
        _reminderState = state;
        _remainingSeconds = state.RemainingSeconds;
        if (state.EndsAt is null ||
            state.Phase is "stopped" or "paused" ||
            state.EndsAt.Value > DateTimeOffset.UtcNow)
        {
            _refreshedExpiredEndsAt = null;
        }

        NotifyTimerState();
    }

    private bool TryBuildSchedule(out ScreenEaseSchedule schedule)
    {
        var validSunrise = TimeOnly.TryParseExact(
            Sunrise,
            "HH:mm",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var sunrise);
        var validSunset = TimeOnly.TryParseExact(
            Sunset,
            "HH:mm",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var sunset);
        if (!validSunrise || !validSunset)
        {
            OperationMessage = "日出和日落时间须使用 HH:mm 格式。";
            schedule = ScreenEaseSchedule.Default;
            return false;
        }

        schedule = new ScreenEaseSchedule(
            UseNightValues,
            UseSchedule,
            sunrise.ToString("HH:mm", CultureInfo.InvariantCulture),
            sunset.ToString("HH:mm", CultureInfo.InvariantCulture));
        return true;
    }

    private bool TryBuildReminder(out ScreenEaseReminder reminder, bool setMessage = true)
    {
        var focusValid = TryBoundedInt(FocusMinutes, 1, 240, out var focus);
        var shortBreakValid = TryBoundedInt(ShortBreakMinutes, 1, 120, out var shortBreak);
        var longBreakValid = TryBoundedInt(LongBreakMinutes, 1, 240, out var longBreak);
        var intervalValid = TryBoundedInt(LongBreakInterval, 1, 12, out var interval);
        var valid = focusValid && shortBreakValid && longBreakValid && intervalValid;
        reminder = new ScreenEaseReminder(
            ReminderEnabled,
            AutoStartNext,
            focus,
            shortBreak,
            longBreak,
            interval);
        if (!valid && setMessage)
        {
            ReminderMessage = "请检查提醒范围：专注 1–240 分钟，短休 1–120 分钟，长休 1–240 分钟，长休间隔 1–12 轮。";
        }
        return valid;
    }

    private static bool TryBoundedInt(string value, int minimum, int maximum, out int parsed)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) &&
               parsed >= minimum && parsed <= maximum;
    }

    private bool CanStartReminder()
    {
        return !IsBusy && _reminderState.Phase == "stopped";
    }

    private bool CanPauseReminder()
    {
        return !IsBusy && _reminderState.Phase is "work" or "short-break" or "long-break";
    }

    private bool CanResumeReminder()
    {
        return !IsBusy && _reminderState.Phase == "paused";
    }

    private bool CanResetReminder()
    {
        return !IsBusy && _reminderState.Phase != "stopped";
    }

    private void NotifyCommandStates()
    {
        ((MptAsyncRelayCommand)ToggleEyeCareCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)SaveModeCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)NewModeCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)ApplyCurrentCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)SaveReminderCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)SaveScheduleCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)SaveAdvancedCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)SaveOverlayCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)ImportLegacyCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)OpenHotkeySettingsCommand).NotifyCanExecuteChanged();
        NotifyTimerCommands();
    }

    private void NotifyTimerState()
    {
        OnPropertyChanged(nameof(ReminderStatusText));
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(RoundCountText));
        NotifyTimerCommands();
    }

    private void NotifyTimerCommands()
    {
        ((MptAsyncRelayCommand)StartReminderCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)PauseReminderCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)ResumeReminderCommand).NotifyCanExecuteChanged();
        ((MptAsyncRelayCommand)ResetReminderCommand).NotifyCanExecuteChanged();
    }
}
