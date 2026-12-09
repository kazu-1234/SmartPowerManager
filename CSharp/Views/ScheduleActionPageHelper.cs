using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPowerManager.Models;
using SmartPowerManager.Services;

namespace SmartPowerManager.Views;

internal static class ScheduleActionPageHelper
{
    /// <summary>
    /// 「次回予定をキャンセル」を続けて押したとき、この時間内の 2 回目以降は無視する。
    /// 1 回押すと画面はすぐ次の予定に変わるので、ダブルクリックすると意図せず次の予定まで消えてしまうのを防ぐ。
    /// </summary>
    private const long CancelNextRepeatGuardMs = 1000;

    /// <summary>
    /// 種類（shutdown / restart）ごとの、最後にキャンセルを受け付けた時点（Environment.TickCount64 のミリ秒）。
    /// DateTime.Now ではなく起動からの経過時間を使うのは、時計を戻したときに長く押せなくなるのを避けるため。
    /// </summary>
    private static readonly Dictionary<string, long> LastCancelNextAt = new();

    public static void RefreshNextSchedule(TextBlock target, ScheduleManager manager, string action)
    {
        var next = manager.GetNextEventForAction(action);
        if (next == null)
        {
            target.Text = Strings.Get("Schedule_NoNext");
            return;
        }

        string actionLabel = action == AppConstants.ActionShutdown
            ? Strings.Get("Action_Shutdown")
            : Strings.Get("Action_Restart");
        target.Text = string.Format(Strings.Get("Schedule_NextFormat"),
            actionLabel,
            next.DateTime.ToString("yyyy-MM-dd HH:mm"),
            GetScheduleTypeLabel(next.ScheduleType));
    }

    /// <summary>
    /// 予定の種類の内部名（daily / weekly / onetime）を、設定カードと同じ画面用の名前（毎日 / 毎週 / 一回限り）にする。
    /// 内部名は保存データや判定に使うので変えず、表示するときだけ置き換える（以前は内部名がそのまま「(daily)」と出ていた）。
    /// </summary>
    private static string GetScheduleTypeLabel(string scheduleType) => scheduleType switch
    {
        "daily" => Strings.Get("Schedule_DailyHeader"),
        "weekly" => Strings.Get("Schedule_WeeklyHeader"),
        "onetime" => Strings.Get("Schedule_OnetimeHeader"),
        _ => scheduleType
    };

    public static async Task<bool> SetDailyWithConflictCheckAsync(
        XamlRoot xamlRoot,
        AppState state,
        string action,
        bool enabled,
        int hour,
        int minute,
        Action refresh)
    {
        if (enabled)
        {
            string? conflict = state.ScheduleManager.CheckConflict(action, "daily", new ConflictTimeInfo
            {
                Hour = hour,
                Minute = minute
            });

            if (conflict != null)
            {
                await ShowErrorAsync(xamlRoot, Strings.Format("Schedule_Conflict", conflict));
                return false;
            }
        }

        state.ScheduleManager.SetDaily(action, enabled, hour, minute);
        state.AddActivityLog(enabled
            ? $"毎日スケジュールを有効化: {hour:00}:{minute:00}"
            : "毎日スケジュールを無効化しました");
        await RefreshThenSyncAsync(state, refresh);
        return true;
    }

    public static async Task AddWeeklyAsync(
        XamlRoot xamlRoot,
        AppState state,
        string action,
        ComboBox weekdayBox,
        CompactTimeInput timeInput,
        Action refresh)
    {
        int weekday = weekdayBox.SelectedIndex;
        if (weekday < 0)
            weekday = 0;

        int hour = timeInput.Time.Hours;
        int minute = timeInput.Time.Minutes;

        string? conflict = state.ScheduleManager.CheckConflict(action, "weekly", new ConflictTimeInfo
        {
            Weekday = weekday,
            Hour = hour,
            Minute = minute
        });

        if (conflict != null)
        {
            await ShowErrorAsync(xamlRoot, Strings.Format("Schedule_Conflict", conflict));
            return;
        }

        state.ScheduleManager.AddWeekly(action, weekday, hour, minute);
        state.AddActivityLog(Strings.Format("Schedule_AddedWeekly", AppConstants.WeekdaysJp[weekday], hour, minute));
        await RefreshThenSyncAsync(state, refresh);
    }

    public static async Task AddOnetimeAsync(
        XamlRoot xamlRoot,
        AppState state,
        string action,
        CompactDateTimeInput dateTimeInput,
        Action refresh)
    {
        var target = dateTimeInput.DateTime;
        if (target <= System.DateTime.Now)
        {
            await ShowErrorAsync(xamlRoot, Strings.Get("Schedule_PastTime"));
            return;
        }

        string dtStr = target.ToString("yyyy-MM-dd HH:mm");
        string? conflict = state.ScheduleManager.CheckConflict(action, "onetime", new ConflictTimeInfo
        {
            TargetDateTime = target
        });

        if (conflict != null)
        {
            await ShowErrorAsync(xamlRoot, Strings.Format("Schedule_Conflict", conflict));
            return;
        }

        state.ScheduleManager.AddOnetime(action, dtStr);
        state.AddActivityLog(Strings.Format("Schedule_AddedOnetime", dtStr));
        await RefreshThenSyncAsync(state, refresh);
    }

    public static async Task QuickHoursLaterAsync(AppState state, string action, int hours, Action refresh)
    {
        state.ScheduleManager.AddOnetimeHoursLater(action, hours);
        state.AddActivityLog(Strings.Format("Schedule_QuickAdded", hours));
        await RefreshThenSyncAsync(state, refresh);
    }

    public static async Task CancelNextAsync(AppState state, string action, Action refresh)
    {
        // 直前のキャンセルから間もない押下はダブルクリックとみなして無視する（UI スレッドだけで触るのでロック不要）
        long now = Environment.TickCount64;
        if (LastCancelNextAt.TryGetValue(action, out long last) && now - last < CancelNextRepeatGuardMs)
            return;

        var next = state.ScheduleManager.GetNextEventForAction(action);
        if (next == null)
            return;

        LastCancelNextAt[action] = now;

        PowerStateHelper.AbortPendingShutdown();
        state.ScheduleManager.ClearPendingAction();

        if (next.ScheduleType == "onetime" && next.ScheduleId != null)
        {
            state.ScheduleManager.RemoveOnetime(next.ScheduleId);
        }
        else
        {
            state.ScheduleManager.SkipDateTime(next.DateTime.ToString("yyyy-MM-dd HH:mm"));
        }

        state.AddActivityLog(Strings.Get("Schedule_Cancelled"));
        await RefreshThenSyncAsync(state, refresh);
    }

    /// <summary>
    /// 予定を変えた直後の画面更新と Pico W への送信。
    /// 変更はこの時点で schedules.json に保存済み。Pico W への送信は、つながらないと
    /// HttpClient のタイムアウト（10 秒）まで待たされるので、先に画面を更新して押した直後に結果を見せる。
    /// 送信は await で待つが UI スレッドは止めない。Pico W の応答で起動予定が書き換わることがあるので、
    /// 送信後にもう一度画面を更新する。
    /// </summary>
    private static async Task RefreshThenSyncAsync(AppState state, Action refresh)
    {
        refresh();
        await state.SyncDevicesAsync(silent: true);
        refresh();
    }

    public static void BindWeeklyList(ListView list, ScheduleManager manager, string action)
    {
        list.ItemsSource = manager.Data.WeeklySchedules
            .Where(s => s.Action == action)
            .Select(s => $"{AppConstants.WeekdaysJp[s.Weekday]} {s.Hour:00}:{s.Minute:00}")
            .ToList();
    }

    public static void BindOnetimeList(ListView list, ScheduleManager manager, string action)
    {
        list.ItemsSource = manager.Data.OnetimeSchedules
            .Where(s => s.Action == action && !s.Executed)
            .Select(s => s.Datetime)
            .ToList();
    }

    private static async Task ShowErrorAsync(XamlRoot xamlRoot, string message)
    {
        var dialog = new ContentDialog
        {
            Title = Strings.Get("Error_Title"),
            Content = message,
            CloseButtonText = Strings.Get("Common_OK"),
            XamlRoot = xamlRoot
        };
        await dialog.ShowAsync();
    }
}
