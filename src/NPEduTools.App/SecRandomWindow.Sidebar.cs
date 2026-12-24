using System.IO;
using System.Text.Json;
using System.Windows;
using NPEduTools.Contracts;

namespace NPEduTools.App;

internal enum SidebarDrawState { Succeeded, Pending, Failed, SetupRequired, Reconciled }

internal sealed record SidebarDrawReceipt(SidebarDrawState State, string Detail, Guid? RequestId = null);

public partial class SecRandomWindow
{
    private sealed record DrawIntent(Guid RequestId, bool FromSidebar, bool NeedsVerification = false,
        SecRandomOperation? Observed = null, bool ReceiptAbsent = false);

    private DrawIntent? _drawIntent;
    internal Guid? PendingDrawId => _drawIntent?.RequestId;
    private SecRandomOperation? _verifiedDraw;
    private bool _verifiedDrawIsManualAbsence;

    internal event Action<SidebarDrawReceipt>? SidebarDrawVerified;

    internal async Task<SidebarDrawReceipt> QuickDrawFromSidebarAsync()
    {
        if (_drawIntent is { } pending) return PendingDrawReceipt(pending.RequestId);
        if (_closing || _busy) return new(SidebarDrawState.Failed, "课堂点名正在处理其他操作，请稍候。");
        _generation++;
        _busy = true;
        Message.Text = "";
        RefreshView();
        Guid? submittedId = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var preflight = await RequestAsync("secrandom.status", cancellationToken: deadline.Token);
            Render(preflight.SecRandom);
            if (preflight.Outcome != "Succeeded" || _state is not { Error: null })
                return new(SidebarDrawState.Failed, "暂时无法核对课堂点名后台。");
            if (string.IsNullOrWhiteSpace(_state.ExecutablePath))
                return new(SidebarDrawState.SetupRequired, "请先在课堂点名设置 SecRandom 程序位置。");
            if (_state.Operation is { State: "Unknown", Action: "quick-draw" } unresolved)
                return SetSidebarDrawPending(unresolved.RequestId, unresolved);
            if (_state.Operation?.State == "Unknown")
                return new(SidebarDrawState.Failed, "请先在课堂点名核实上次操作。");
            if (_state.Operation?.State == "Running")
                return new(SidebarDrawState.Failed, "SecRandom 正在执行另一项操作，请稍候。");

            Guid id = Guid.NewGuid();
            submittedId = id;
            _drawIntent = new(id, FromSidebar: true);
            var response = await RequestAsync("secrandom.command", command: new("quick-draw"), requestId: id, cancellationToken: deadline.Token);
            Render(response.SecRandom);
            if (response.Outcome == "Rejected")
            {
                if (response.SecRandom?.Operation is { Action: "quick-draw", State: "Unknown" } original)
                    return SetSidebarDrawPending(original.RequestId, original);
                _drawIntent = null;
                return new(response.ErrorCode == "PathMissing" ? SidebarDrawState.SetupRequired : SidebarDrawState.Failed,
                    "后台未接受本次闪抽，请在课堂点名核对。");
            }
            if (response.Outcome is not ("Accepted" or "Succeeded")) return SetSidebarDrawPending(id);
            var operation = MatchingDraw(response, id);
            while (operation is null or { State: "Running" })
            {
                await Task.Delay(250, deadline.Token);
                var lookup = await ReadDrawAsync(id, deadline.Token);
                operation = lookup.Operation;
                if (operation is null) return SetSidebarDrawPending(id);
            }
            if (!IsFinalDraw(operation)) return SetSidebarDrawPending(id, operation);
            // The workspace can still show this exact result even if the general status
            // snapshot has already moved on to a different operation.
            CompleteDraw(operation);
            return ConfirmedSidebarDraw(operation);
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            Render(null);
            if (submittedId is { } id) return SetSidebarDrawPending(id);
            Message.Text = "未收到可靠回执，未提交新的闪抽。";
            return new(SidebarDrawState.Failed, "后台连接待确认，未提交新的闪抽。");
        }
        finally { _busy = false; RefreshView(); }
    }

    internal async Task VerifySidebarDrawAsync(bool confirmMissing = false)
    {
        if (_closing || _busy || _drawIntent is not { } intent) return;
        _generation++;
        _busy = true;
        RefreshView();
        try
        {
            var (operation, absent) = await ReadDrawAsync(intent.RequestId, _lifetime.Token);
            _drawIntent = intent with { Observed = operation, ReceiptAbsent = absent, NeedsVerification = true };
            if (IsFinalDraw(operation)) CompleteDraw(operation!);
            else if (confirmMissing && absent) MarkDrawReconciled(intent.RequestId, manualAbsence: true);
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            _drawIntent = intent with { NeedsVerification = true, ReceiptAbsent = false };
            Render(null);
        }
        finally { _busy = false; RefreshView(); }
    }

    private void CompleteDraw(SecRandomOperation operation, bool manualAbsence = false)
    {
        bool hadIntent = _drawIntent is not null;
        bool wasPending = _drawIntent?.NeedsVerification == true;
        _verifiedDraw = operation;
        _verifiedDrawIsManualAbsence = manualAbsence;
        if (_pendingReconciliation?.RequestId == operation.RequestId) _pendingReconciliation = null;
        _drawIntent = null;
        var receipt = ConfirmedSidebarDraw(operation);
        Message.Text = wasPending ? receipt.Detail : "";
        // The sidebar may have joined a normally running draw from the page.
        if (hadIntent) SidebarDrawVerified?.Invoke(receipt);
    }

    private void MarkDrawReconciled(Guid id, bool manualAbsence = false)
    {
        const string detail = "已核实这次闪抽。";
        CompleteDraw(new(id, "quick-draw", "Acknowledged", detail, DateTimeOffset.UtcNow), manualAbsence);
    }

    private SidebarDrawReceipt SetSidebarDrawPending(Guid id, SecRandomOperation? operation = null)
    {
        _drawIntent = new(id, FromSidebar: true, NeedsVerification: true, Observed: operation);
        return PendingDrawReceipt(id);
    }

    private static SidebarDrawReceipt PendingDrawReceipt(Guid id) =>
        new(SidebarDrawState.Pending, "回执未确认，请到课堂点名核实。", id);

    private static bool IsFinalDraw(SecRandomOperation? operation) =>
        operation is { State: "Succeeded" or "Failed" or "Acknowledged" };

    private static SidebarDrawReceipt ConfirmedSidebarDraw(SecRandomOperation operation) => operation.State switch
    {
        "Succeeded" => new(SidebarDrawState.Succeeded, "本次闪抽已完成。", operation.RequestId),
        "Acknowledged" => new(SidebarDrawState.Reconciled, "已核实这次闪抽。", operation.RequestId),
        _ => new(SidebarDrawState.Failed, "本次闪抽未完成，请在课堂点名查看。", operation.RequestId)
    };

    private async Task<(SecRandomOperation? Operation, bool Absent)> ReadDrawAsync(Guid id, CancellationToken token)
    {
        var response = await RequestAsync("secrandom.receipt", operationId: id, cancellationToken: token);
        if (response.ErrorCode == "UnknownCapability")
            response = await RequestAsync("secrandom.status", cancellationToken: token);
        return (response is { Outcome: "Succeeded", SecRandom.Error: null } ? MatchingDraw(response, id) : null,
            response is { Outcome: "Rejected", ErrorCode: "SecRandomReceiptNotFound" });
    }

    private static SecRandomOperation? MatchingDraw(HostResponse response, Guid id) =>
        response.SecRandom?.Operation is { Action: "quick-draw" } operation && operation.RequestId == id
            ? operation : null;

    private static bool IsConnectionError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or JsonException;

    private async void CheckSidebarDrawClicked(object sender, RoutedEventArgs e) => await VerifySidebarDrawAsync();
}
