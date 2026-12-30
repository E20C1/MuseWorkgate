using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Muse;

public partial class MainWindow : Window
{
    private Target target = Target.Demo;
    private Receiver? receiver;
    private TaskCompletionSource<bool>? decision;
    private CancellationTokenSource? current;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private DateTimeOffset expiry;
    private bool starting, stopping, closing, failed;
    private int generation;

    public MainWindow()
    {
        InitializeComponent();
        FileLabel.Text = target.Label + "　" + Inspection.Demo;
        Candidate.Text = Inspection.Example;
        SystemEvents.SessionSwitch += Switch;
        SystemEvents.PowerModeChanged += Power;
        Closing += async (_, e) => {
            if (closing) return;
            e.Cancel = true;
            if (stopping) return;
            await Stop();
            closing = true;
            clock.Stop();
            SystemEvents.SessionSwitch -= Switch;
            SystemEvents.PowerModeChanged -= Power;
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
        };
        clock.Tick += async (_, _) => {
            if (decision != null)
            {
                int seconds = (int)Math.Ceiling((expiry - DateTimeOffset.UtcNow).TotalSeconds);
                Remaining.Text = $"残り {Math.Max(seconds, 0)} 秒";
                if (seconds <= 0) decision.TrySetCanceled();
            }
            if (receiver != null && !stopping)
            {
                try
                {
                    if (receiver.Stopping.IsCancellationRequested || !receiver.Address.Equals(Receiver.TailAddress()))
                        await Stop();
                }
                catch { await Stop(); }
            }
        };
        clock.Start();
    }

    private void Switch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason != SessionSwitchReason.SessionUnlock) _ = Dispatcher.InvokeAsync(Stop);
    }

    private void Power(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange) _ = Dispatcher.InvokeAsync(Stop);
    }

    private void Controls()
    {
        bool idle = !starting && !stopping && current == null && !failed && !closing;
        Picker.IsEnabled = idle && receiver == null;
        Actions.IsEnabled = idle;
        KeyText.IsEnabled = StartButton.IsEnabled = idle && receiver == null;
        StopButton.IsEnabled = !stopping && (starting || receiver != null || current != null);
    }

    private void ChooseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "JSON|*.json", DereferenceLinks = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            target = Target.Select(dialog.FileName);
            FileLabel.Text = target.Label;
            Result.Text = "対象を登録しました。";
        }
        catch
        {
            Result.Text = "登録できません。固定ドライブ上の1 MiB以下のJSONを選んでください。対象は変更されていません。";
        }
    }

    private void DemoClick(object sender, RoutedEventArgs e)
    {
        target = Target.Demo;
        FileLabel.Text = target.Label + "　" + Inspection.Demo;
        Candidate.Text = Inspection.Example;
        Result.Text = "サンプルを読み込みました。";
    }

    private async void ValidateClick(object sender, RoutedEventArgs e) => await Review(Request.Create("local", null), default);
    private async void PreviewClick(object sender, RoutedEventArgs e) => await Review(Request.Create("local", Candidate.Text), default);
    private void RejectClick(object sender, RoutedEventArgs e) => decision?.TrySetResult(false);
    private void AllowClick(object sender, RoutedEventArgs e) => decision?.TrySetResult(true);
    private async void StopClick(object sender, RoutedEventArgs e) => await Stop();

    private async Task<Summary> Review(Request job, CancellationToken peer)
    {
        bool local = job.Session == "local";
        if (current != null || stopping || closing || failed || starting) return new("BUSY");
        if (!local && (receiver?.Fingerprint != job.Session || peer.IsCancellationRequested)) return new("STOPPED");
        var selected = target;
        string operation = job.Candidate == null ? "構文検査" : "変更プレビュー";
        string origin = local ? "このPC" : "登録済みの相手（Tailscale）";
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(peer);
        current = scope;
        Controls();
        Report report;
        try
        {
            expiry = DateTimeOffset.FromUnixTimeSeconds(job.Issued + 60);
            var remaining = expiry - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new OperationCanceledException();
            scope.CancelAfter(remaining > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : remaining);
            decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Details.Text = $"{origin}   /   {operation}\n対象　{selected.Label}\n" +
                (local ? "結果はこの画面だけに表示されます。" : "合否・件数・エラー位置だけを返します。元の内容やパスは返しません。");
            Proposal.Visibility = job.Candidate == null ? Visibility.Collapsed : Visibility.Visible;
            Proposal.Text = job.Candidate ?? "";
            Approval.Visibility = Visibility.Visible;
            Page.ScrollToTop();
            Remaining.Text = "";
            Reject.Focus();
            bool allow = await decision.Task.WaitAsync(scope.Token);
            scope.Token.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= expiry) throw new OperationCanceledException();
            decision = null;
            Approval.Visibility = Visibility.Collapsed;
            if (!allow) report = new(new("DENIED"));
            else
            {
                scope.CancelAfter(TimeSpan.FromSeconds(10));
                var token = scope.Token;
                report = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var bytes = selected.Snapshot();
                    return Inspection.Inspect(bytes, job.Candidate == null ? null : Encoding.UTF8.GetBytes(job.Candidate), token);
                }, token).WaitAsync(token);
                token.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) { report = new(new(DateTimeOffset.UtcNow >= expiry ? "EXPIRED" : "CANCELLED")); }
        catch (IOException) { report = new(new("TARGET_CHANGED")); }
        catch (Exception) { report = new(new("FAILED")); }
        finally
        {
            Approval.Visibility = Visibility.Collapsed;
            Proposal.Clear();
            current = null;
            decision = null;
            Controls();
        }
        var r = report.Result;
        string message = r.Status switch {
            "VALID" => "構文に問題はありません。重複キーもありません。",
            "PREVIEW" => $"追加 {r.Added} 件    変更 {r.Changed} 件    削除 {r.Removed} 件\n{report.LocalDetail}",
            "DENIED" => "依頼を拒否しました。",
            "TARGET_CHANGED" => "対象を再確認できません。ファイルを選び直してください。",
            "DUPLICATE_KEY" or "CANDIDATE_DUPLICATE" => "同じオブジェクト内に重複キーがあります。",
            "INVALID_JSON" or "INVALID_CANDIDATE" => $"{(r.Status == "INVALID_JSON" ? "対象" : "候補")}の構文エラー　{r.Line} 行 / {r.Column} バイト目",
            "OBJECT_REQUIRED" => "比較には2つのJSONオブジェクトが必要です。",
            "CANCELLED" or "EXPIRED" => "依頼を取り消しました。停止または時間切れです。",
            "TOO_LARGE" => "サイズの上限を超えています。",
            _ => "処理できませんでした。"
        };
        Result.Text = message;
        History.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}　{origin}　{operation}　{r.Status}");
        if (History.Items.Count > 100) History.Items.RemoveAt(100);
        return r;
    }

    private async void StartClick(object sender, RoutedEventArgs e)
    {
        int version = ++generation;
        starting = true;
        Controls();
        try
        {
            byte[] publicKey = Convert.FromBase64String(KeyText.Text.Trim());
            var next = await Receiver.StartAsync(publicKey,
                (job, token) => Dispatcher.InvokeAsync(() => Review(job, token)).Task.Unwrap());
            if (version != generation || closing) { await next.DisposeAsync(); return; }
            receiver = next;
            Connection.Text = next.Url + " " + next.Fingerprint;
            Status.Text = "外部受付中  ·  最長30分";
        }
        catch { Connection.Text = "開始できません。公開鍵とTailscaleの接続を確認してください。"; }
        finally { starting = false; Controls(); }
    }

    private async Task Stop()
    {
        if (stopping) return;
        generation++;
        stopping = true;
        Controls();
        current?.Cancel();
        decision?.TrySetCanceled();
        Status.Text = "停止確認中";
        Connection.Clear();
        KeyText.Clear();
        var old = receiver;
        receiver = null;
        try
        {
            if (old != null) await old.DisposeAsync();
            if (!failed) Status.Text = "外部受付  ·  停止中";
        }
        catch { failed = true; Status.Text = "停止未確認  ·  アプリを終了してください"; }
        finally { stopping = false; Controls(); }
    }
}
