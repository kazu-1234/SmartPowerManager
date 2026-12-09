using SmartPowerManager.Models;

namespace SmartPowerManager.Services;

public sealed class SyncCoordinatorService
{
    public event Action<string>? LogAdded;

    /// <summary>
    /// Pico W への送信を 1 本ずつに並べるための鍵。画面は送信を待たずに更新するので、続けて操作すると
    /// 送信が重なり、古い内容の送信が後から届いて Pico W 側が古い予定に戻るおそれがあるため。
    /// </summary>
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    /// <summary>
    /// 鍵が空くのを待っている送信の数。送る内容は送信を始めるときの最新の設定なので、
    /// 待ちが 1 本あれば後から来た分はそれに任せて省く（つながらない Pico W に 10 秒ずつ何本も並べない）。
    /// </summary>
    private int _waitingSends;

    public async Task SyncToDevicesAsync(ScheduleManager scheduleManager, bool silent = false)
    {
        var data = scheduleManager.Data;
        string ip = data.PicoSettings.Ip?.Trim() ?? string.Empty;
        bool hasPico = !string.IsNullOrWhiteSpace(ip) && ip != AppConstants.DefaultPicoIp;

        if (!hasPico)
        {
            if (!silent)
                LogAdded?.Invoke("Pico W IP を設定してください");
            return;
        }

        // すでに待っている送信があれば、それが最新の設定を送るので、この呼び出しは省く。
        // ただし silent でない送信（手動の同期ボタン）は、送信中・失敗のログを見せるため省かずに並ぶ。
        if (Interlocked.Increment(ref _waitingSends) > 1 && silent)
        {
            Interlocked.Decrement(ref _waitingSends);
            return;
        }

        await _sendGate.WaitAsync();
        Interlocked.Decrement(ref _waitingSends);
        try
        {
            if (!silent)
                LogAdded?.Invoke("設定を送信中...");

            // 鍵を取ったあとで読み直す（待っている間に IP などの設定が変わっていても最新を使う）
            data = scheduleManager.Data;
            string result = await PicoSyncService.SyncAsync(data, scheduleManager);
            LogAdded?.Invoke(result);
        }
        catch (Exception ex)
        {
            if (!silent)
                LogAdded?.Invoke($"Pico W 通信失敗: {ex.Message}");
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
