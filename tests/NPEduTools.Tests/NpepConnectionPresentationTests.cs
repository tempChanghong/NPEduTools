using NPEduTools.App;
using NPEduTools.Contracts;

namespace NPEduTools.Tests;

public sealed class NpepConnectionPresentationTests
{
    [Theory]
    [InlineData(192, "")]
    [InlineData(168, "7 天内到期")]
    [InlineData(1, "今天到期")]
    [InlineData(0, "待核对")]
    [InlineData(-1, "待核对")]
    public void ExpiryIsAnAdvisoryOnly(int hours, string expected)
    {
        var now = new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 10, 10)));
        var expires = now.AddHours(hours);
        var state = State() with { Catalogue = new() { ["credentialExpiresAt"] = expires.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture) } };
        var (detail, reminder) = NpepConnectionPresentation.CredentialExpiry(state, now);
        Assert.Contains(expires.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), detail);
        if (expected == "") Assert.Empty(reminder);
        else Assert.Contains(expected, reminder);
        Assert.StartsWith(NpepConnectionPresentation.Title(state), NpepConnectionPresentation.HomeStatus(state, now));
        Assert.Empty(NpepConnectionPresentation.CredentialExpiry(state with { State = "SUSPENDED" }, now).Reminder);
        Assert.Empty(NpepConnectionPresentation.CredentialExpiry(state with { State = "UNPAIRED" }, now).Detail);
    }

    [Fact]
    public void ExpiryHandlesLegacyHostAndClockSkew()
    {
        var now = DateTimeOffset.UnixEpoch;
        Assert.Empty(NpepConnectionPresentation.CredentialExpiry(State(), now).Reminder);
        var state = State(connection: "ONLINE") with { Catalogue = new() { ["credentialExpiresAt"] = "2027-01-01T00:00:00Z" }, LastReceivedAt = "2026-12-31T23:00:00Z" };
        Assert.Contains("核对系统时间", NpepConnectionPresentation.HomeStatus(state, now));
        Assert.DoesNotContain("到期", NpepConnectionPresentation.HomeStatus(state, now));
        var offline = state with { Connection = "OFFLINE", LastReceivedAt = "2026-11-01T00:00:00Z" };
        Assert.Contains("到期", NpepConnectionPresentation.HomeStatus(offline, new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(true, "查找班级大屏")]
    [InlineData(false, "管理员审批")]
    public void EmptyDirectoryUsesAvailableAdmissionRoute(bool lookup, string action)
    {
        var state = State("UNPAIRED", "VERIFIED") with
        {
            Catalogue = new() { ["items"] = new System.Text.Json.Nodes.JsonArray(), ["supportsLookup"] = lookup }
        };
        Assert.Contains(action, NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void RefusalDoesNotImplyExpiryOrRevocation()
    {
        var state = State("SUSPENDED", "STOPPED", "AUTH_INVALID") with
        {
            Catalogue = new() { ["refusedRequestId"] = "12345678-1234-5678-90ab-112233445566" }
        };
        var cause = NpepConnectionPresentation.Cause(state.Error, state);
        Assert.Contains("连接被拒绝", cause);
        Assert.Contains("123456781234", cause);
        Assert.DoesNotContain("112233445566", cause);
        Assert.Contains("核对学校服务地址和设备授权", NpepConnectionPresentation.NextAction(state));
        Assert.DoesNotContain("解绑", NpepConnectionPresentation.NextAction(state));
        Assert.Contains("到期", NpepConnectionPresentation.Cause("CREDENTIAL_EXPIRED"));
        Assert.Contains("被撤销", NpepConnectionPresentation.Cause("DEVICE_REVOKED"));
        Assert.Contains("查找班级大屏", NpepConnectionPresentation.NextAction(State("CREATING", "STOPPED", "PAIRING_CODE_UNAVAILABLE")));
    }

    [Theory]
    [InlineData("TEMPORARILY_UNAVAILABLE", "暂时不可用")]
    [InlineData("RATE_LIMITED", "请求频率")]
    [InlineData("DEVICE_RESPONSE_UNCONFIRMED", "回执无法核实")]
    public void TransientHttpFailuresExplainCauseWithoutClaimingLostPairing(string code, string cause)
    {
        var state = State("ACTIVE", "OFFLINE", code);
        Assert.Contains(cause, NpepConnectionPresentation.Cause(code));
        Assert.Contains("自动重试", NpepConnectionPresentation.Title(state));
        Assert.Contains("无需重新配对", NpepConnectionPresentation.NextAction(state));
    }

    [Theory]
    [InlineData("ONLINE")]
    [InlineData("OFFLINE")]
    public void Expired_status_sample_has_clear_cause_and_automatic_retry_advice(string connection)
    {
        var state = State("ACTIVE", connection, "SAMPLE_TOO_OLD");
        Assert.Equal("已配对 · 状态待重新上报", NpepConnectionPresentation.Title(state));
        var cause = NpepConnectionPresentation.Cause(state.Error);
        Assert.Contains("样本已过期", cause);
        Assert.Contains("等待新的有效回执", cause);
        Assert.DoesNotContain("未发送", cause);
        Assert.Contains("重新采样并自动重试", NpepConnectionPresentation.NextAction(state));
    }
    [Fact]
    public void ConfirmedMarkRequiresAnActiveOnlineReceipt()
    {
        var online = State(connection: "ONLINE") with { LastReceivedAt = "2026-10-14T12:00:00.000Z" };
        Assert.True(NpepConnectionPresentation.HasConfirmedReceipt(online));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(null));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { LastReceivedAt = "invalid" }));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { Connection = "OFFLINE" }));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { State = "SUSPENDED" }));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { ReportingPaused = true }));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { Busy = true }));
        Assert.False(NpepConnectionPresentation.HasConfirmedReceipt(online with { Error = "SAMPLE_TOO_OLD" }));
    }

    private static NpepState State(string stage = "ACTIVE", string connection = "OFFLINE", string? error = null) =>
        new(1, stage, connection, "后台状态说明", Error: error);

    [Fact]
    public void Offline_snapshot_with_only_a_historical_receipt_identifies_its_expiry()
    {
        var expired = State() with { LastReceivedAt = "2026-10-14T12:00:00.000Z" };
        Assert.Equal("等待学校确认设备状态", NpepConnectionPresentation.Title(expired));
        Assert.Equal("学校已超过 60 秒未确认设备状态。后台会继续上报，无需重新配对。", NpepConnectionPresentation.NextAction(expired));
        Assert.Equal("暂时离线 · 自动重试",
            NpepConnectionPresentation.Title(expired with { Error = "NETWORK_UNAVAILABLE" }));
        Assert.Equal("已配对 · 互联已暂停",
            NpepConnectionPresentation.Title(expired with { ReportingPaused = true }));
    }

    [Fact]
    public void TlsRetryRetainsValidationAndDoesNotClaimOnline()
    {
        var state = State(error: "TLS_VALIDATION_FAILED");
        Assert.Contains("自动重试", NpepConnectionPresentation.Title(state));
        Assert.DoesNotContain("学校已收到设备状态", NpepConnectionPresentation.Title(state));
        Assert.Contains("证书验证失败", NpepConnectionPresentation.Cause(state.Error));
        Assert.Contains("持续自动重试", NpepConnectionPresentation.NextAction(state));
        Assert.Contains("每次仍验证证书", NpepConnectionPresentation.NextAction(state));
        Assert.DoesNotContain(state.Error!, NpepConnectionPresentation.Cause(state.Error));
    }

    [Theory]
    [InlineData("UNPAIRED")]
    [InlineData("CREATING")]
    [InlineData("CONFIRMING")]
    public void OrdinaryOfflineCommandDoesNotPromiseAutomaticRecovery(string stage)
    {
        var state = State(stage, error: "NETWORK_UNAVAILABLE");
        Assert.DoesNotContain("自动重试", NpepConnectionPresentation.Title(state));
        Assert.Contains("恢复原操作", NpepConnectionPresentation.NextAction(state));
        state = state with { Error = "TLS_VALIDATION_FAILED" };
        Assert.Contains("自动重试", NpepConnectionPresentation.Title(state));
    }

    [Fact]
    public void StoppedConnectionDoesNotInheritOfflineRetry()
    {
        var state = State(connection: "STOPPED");
        Assert.Contains("连接已停止", NpepConnectionPresentation.Title(state));
        Assert.Contains("重新连接", NpepConnectionPresentation.NextAction(state));
        Assert.Contains("不会按离线状态自动重试", NpepConnectionPresentation.NextAction(state));
        state = state with { Error = "SESSION_SUPERSEDED" };
        Assert.Contains("不要反复重连争抢", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void PauseKeepsBindingAndRequiresExplicitResume()
    {
        var state = State(error: "TLS_VALIDATION_FAILED") with { ReportingPaused = true };
        Assert.Contains("互联已暂停", NpepConnectionPresentation.Title(state));
        Assert.DoesNotContain("自动重试", NpepConnectionPresentation.NextAction(state));
        Assert.Contains("恢复互联", NpepConnectionPresentation.NextAction(state));
        Assert.Contains("互联不会自动恢复", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void SchoolSuspensionAndUnreadableStoreOverridePauseAndBusy()
    {
        var state = State("SUSPENDED") with { ReportingPaused = true, Busy = true };
        Assert.Equal("学校连接已停用", NpepConnectionPresentation.Title(state));
        Assert.Contains("学校管理员", NpepConnectionPresentation.NextAction(state));
        Assert.DoesNotContain("恢复互联", NpepConnectionPresentation.NextAction(state));
        state = state with { State = "STORE_UNAVAILABLE" };
        Assert.Contains("凭据暂不可用", NpepConnectionPresentation.Title(state));
        Assert.Contains("保留原凭据", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void BusyOperationDoesNotClaimItsOldOnlineState()
    {
        var state = State(connection: "ONLINE") with { Busy = true };
        Assert.Contains("正在处理", NpepConnectionPresentation.Title(state));
        Assert.DoesNotContain("学校已收到设备状态", NpepConnectionPresentation.Title(state));
        Assert.Contains("不要重复提交", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void UnknownConnectionOrStageCannotClaimOnlineOrRetry()
    {
        foreach (var state in new[] { State(connection: "NEW_CONNECTION"), State("NEW_STAGE", "OFFLINE", "TLS_VALIDATION_FAILED") })
        {
            Assert.Contains("待核实", NpepConnectionPresentation.Title(state));
            Assert.DoesNotContain("学校已收到设备状态", NpepConnectionPresentation.Title(state));
            Assert.DoesNotContain("持续自动重试", NpepConnectionPresentation.NextAction(state));
        }
        Assert.Contains("后台状态未确认", NpepConnectionPresentation.Title(null));
        Assert.Contains("不要重复配对", NpepConnectionPresentation.NextAction(null));
    }

    [Fact]
    public void InvalidResponseDirectsUserToBackendInsteadOfRepeatedPairing()
    {
        var state = State("UNPAIRED", "STOPPED", "INVALID_RESPONSE");
        Assert.Contains("互联响应", NpepConnectionPresentation.Cause(state.Error));
        Assert.Contains("后端地址", NpepConnectionPresentation.NextAction(state));
        Assert.DoesNotContain("重新配对", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void UnknownErrorsHaveChineseFallbackAndRawEvidenceWithoutCredentialDump()
    {
        var id = Guid.NewGuid();
        var state = State(error: "NEW_ERROR") with { OperationId = id, Server = new() { ["testSecret"] = "do-not-render" } };
        Assert.Contains("尚未识别", NpepConnectionPresentation.Cause(state.Error));
        string details = NpepConnectionPresentation.Details(state, null, null, null);
        Assert.Contains("NEW_ERROR", details);
        Assert.Contains(id.ToString(), details);
        Assert.Contains(state.Message, details);
        Assert.DoesNotContain("do-not-render", details);
    }

    [Fact]
    public void Binding_summary_keeps_current_TLS_guidance_when_a_command_is_rejected()
    {
        var state = State(error: "TLS_VALIDATION_FAILED");
        string advice = NpepConnectionPresentation.NextAction(state, "NpepStateChanged");
        Assert.Contains("学校地址、本机系统时间和服务器证书", advice);
        Assert.Contains("持续自动重试", advice);
        Assert.Contains("操作错误码：NpepStateChanged", NpepConnectionPresentation.Details(state, "NpepStateChanged", Guid.NewGuid(), "操作仍在进行"));
        Assert.Contains("刷新", NpepConnectionPresentation.NextAction(state with { State = "PENDING" }, "NpepStateChanged"));
    }

    [Theory]
    [InlineData(false, "解绑结果待确认", "请刷新")]
    [InlineData(true, "正在解除绑定", "请等待")]
    public void Unpairing_distinguishes_in_progress_from_an_unconfirmed_result(bool busy, string title, string nextAction)
    {
        var state = State("UNPAIRING", "STOPPED") with { Busy = busy };
        Assert.Equal(title, NpepConnectionPresentation.Title(state));
        Assert.StartsWith(nextAction, NpepConnectionPresentation.NextAction(state));
        Assert.DoesNotContain("自动重试", NpepConnectionPresentation.NextAction(state));
    }

    [Fact]
    public void ConnectingDoesNotClaimFirstReceiptAndPendingApprovalContinuesPolling()
    {
        var state = State(connection: "CONNECTING");
        Assert.Contains("正在连接", NpepConnectionPresentation.Title(state));
        Assert.Contains("新的回执", NpepConnectionPresentation.NextAction(state));
        state = State("PENDING", "OFFLINE", "NETWORK_UNAVAILABLE");
        Assert.Contains("自动重试", NpepConnectionPresentation.Title(state));
        Assert.Contains("无需重新配对", NpepConnectionPresentation.NextAction(state));
    }
}
