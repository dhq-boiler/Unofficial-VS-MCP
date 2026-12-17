using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DebugWatchdog;

public partial class MainWindow : Window
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
    private int runNumber;
    private int probeCount;

    public MainWindow() => InitializeComponent();

    private async void RunCase(object sender, RoutedEventArgs args)
    {
        if (!Cases.IsEnabled) return;
        Cases.IsEnabled = false;
        var button = (Button)sender;
        var scenario = AutomationProperties.GetAutomationId(button);
        var run = ++runNumber;
        var elapsed = Stopwatch.StartNew();
        var label = $"{run} 回目・{button.Content}";
        try
        {
            SetStatus($"実行中　{label}");
            Debug.WriteLine($"[DebugWatchdog] run={run} case={scenario} start");
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Background);
            switch (scenario)
            {
                case "UiSleep":
                    Thread.Sleep(Duration);
                    break;
                case "TaskResult":
                    _ = GetDelayedResultAsync().Result;
                    break;
                case "LockCycle":
                    await RunLockCycleAsync();
                    break;
                case "CpuLoop":
                    RunCpuLoop();
                    break;
                case "HealthyAsync":
                    await Task.Delay(Duration);
                    break;
            }
            SetStatus($"復帰　{label}（{elapsed.Elapsed.TotalSeconds:F1} 秒）");
            Debug.WriteLine($"[DebugWatchdog] run={run} case={scenario} end elapsedMs={elapsed.ElapsedMilliseconds}");
        }
        catch (Exception error)
        {
            SetStatus($"実演中断　{label}：{error.Message}");
            Debug.WriteLine($"[DebugWatchdog] run={run} case={scenario} error={error}");
        }
        finally
        {
            Cases.IsEnabled = true;
        }
    }

    private static async Task<bool> GetDelayedResultAsync()
    {
        // UI コンテキストに戻すと Result を待つ側と永久に待ち合う。
        await Task.Delay(Duration).ConfigureAwait(false);
        return true;
    }

    private static async Task RunLockCycleAsync()
    {
        var first = new object();
        var second = new object();
        using var rendezvous = new Barrier(2);
        void WaitInOrder(object own, object other)
        {
            lock (own)
            {
                if (!rendezvous.SignalAndWait(TimeSpan.FromSeconds(2)))
                    throw new TimeoutException("ロックを取得するスレッドの合流がタイムアウトしました。");
                // 2 個目にも lock を使うと循環を自動解除できない。
                if (Monitor.TryEnter(other, Duration))
                    Monitor.Exit(other);
            }
        }

        var worker = Task.Run(() => WaitInOrder(second, first));
        try
        {
            WaitInOrder(first, second);
        }
        finally
        {
            await worker;
        }
    }

    private static void RunCpuLoop()
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < Duration)
            Thread.SpinWait(2048);
    }

    private void CheckResponse(object sender, RoutedEventArgs args) =>
        ProbeStatus.Text = $"応答確認 {++probeCount} 回（{DateTime.Now:HH:mm:ss}）";

    private void SetStatus(string message)
    {
        Status.Text = message;
        var fade = SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(0.8, 1, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop }
            : null;
        Status.BeginAnimation(OpacityProperty, fade);
    }
}
