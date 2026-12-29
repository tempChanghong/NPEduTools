using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using NPEduTools.Contracts;

namespace NPEduTools.App;

/// <summary>Shared settings/OOBE session. Host remains the sole owner of pairing and credentials.</summary>
public sealed class NpepConnectionSession(Func<HostRequest, CancellationToken, Task<HostResponse>> request,
    CancellationToken lifetime = default, Func<HostRequest, Task<HostRequest?>>? authorize = null) : INotifyPropertyChanged
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NpepState? _state;
    private string _origin = "", _deviceName = "教室大屏";
    private string _userCode = "";
    private string? _catalogueSeen;
    private IReadOnlyList<ClassChoice> _classes = [];
    private enum CatalogueView { Quick, Editing, Lookup }
    private sealed record LookupPage(string School, string Class, string? After);
    private CatalogueView _catalogueView;
    private LookupPage? _lookupPage;
    private readonly List<string?> _lookupCursors = [];
    private string _schoolQuery = "", _classQuery = "";
    private string? _lookupFailure;
    private bool _lookupReady;
    private Guid? _lookupInHost;
    internal int ClassSelectionRevision { get; private set; }
    public string UserCode { get => _userCode; set { _userCode = value; Changed(); } }
    private (string? Origin, string Instance, string Epoch)? _providerSeen;
    private string? _serverSeen, _approvalSeen, _feedback;
    internal int ProviderRevision { get; private set; }
    private string? _feedbackCode;
    private Guid? _feedbackRequestId;
    private SchoolAccessPreset? _pendingSchoolPreset, _appliedSchoolPreset;
    private bool _working, _mutating, _originEdited, _serverConfirmed, _bindingConfirmed, _admissionReplyUnconfirmed;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal event Action? BindingChanged;
    private void Changed() => PropertyChanged?.Invoke(this, new(""));
    private static string Text(JsonObject? value, string key) => value?[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";

    public string Origin
    {
        get => _origin;
        set
        {
            _originEdited = true;
            if (_origin == value) return;
            _origin = value;
            _pendingSchoolPreset = _appliedSchoolPreset = null;
            ResetProviderDrafts();
            Changed();
        }
    }
    private void ResetProviderDrafts()
    {
        ProviderRevision++;
        _serverConfirmed = false;
        _userCode = "";
        ResetClassSelection();
    }
    public string DeviceName { get => _deviceName; set { _deviceName = value; Changed(); } }
    public bool ServerConfirmed
    {
        get => _serverConfirmed;
        set
        {
            if (_serverConfirmed == value) return;
            _serverConfirmed = value;
            if (value && _appliedSchoolPreset is { } preset && ShowClassLookup && _schoolQuery.Length == 0)
                _schoolQuery = preset.SchoolCode ?? preset.SchoolName;
            if (!value)
            {
                ResetClassSelection();
                UpdateCatalogue();
            }
            Changed();
        }
    }
    public bool BindingConfirmed { get => _bindingConfirmed; set { _bindingConfirmed = value; Changed(); } }
    public bool IsWorking => _working || _state?.Busy == true;
    private bool Available => !_working && _state is { Busy: false };
    internal bool HasPendingApplication => _state?.State is "PENDING" or "APPROVED" or "CONFIRMING";
    public bool HasPairing => _state?.State == "ACTIVE";
    public long? Revision => _state?.Revision;
    internal Guid? OperationId => _state?.OperationId;
    public bool CanFinish => Available && HasPairing;
    public bool CanRefresh => !_working;
    public string RefreshLabel => _admissionReplyUnconfirmed ? "核对原申请" : "刷新";
    public bool ShowAddressEditor => ShowCreate || _state is null && !_admissionReplyUnconfirmed;
    public bool ShowCurrentAddress => _state is not null && !ShowAddressEditor;
    internal void OfferSchoolAccessPreset(SchoolAccessPreset? preset)
    {
        if (!_originEdited && _appliedSchoolPreset is null && !_admissionReplyUnconfirmed)
            _pendingSchoolPreset = preset;
    }

    public string SchoolAccessPresetLabel => ShowCreate && _appliedSchoolPreset is { } preset
        ? $"NPDownloader 预填 · {preset.SchoolName}" +
            (preset.SchoolCode is { } code ? $"（{code}）" : "") + "。请核对服务，再选择本班大屏。"
        : "";

    public string ProviderHint => _state is null ? "后台状态尚未确认，可先填写地址；恢复后台连接后再检查服务。"
        : ShowCreate ? "请填写学校提供的服务地址，然后检查服务。"
        : "此地址属于当前申请或绑定。更换学校服务前，需先取消申请或解除绑定，再核对新地址并重新配对。";
    public bool ShowCreate => _state?.State == "UNPAIRED";
    public bool ShowServer => ShowCreate && _state?.Server is not null;
    public bool SchoolVerified => HasCatalogueProvider && ServerConfirmed;
    public bool ShowServiceEntry => ShowAddressEditor && !SchoolVerified;
    public bool ShowInspectedService => HasCatalogueProvider && !ServerConfirmed;
    public bool HasSchoolDirectory => ProviderCatalogue is not null;
    public bool UseAlternatePairing => SchoolVerified && !ShowClassLookup && !HasClasses;
    public bool ShowApprovalReview => ShowBinding && !ShowBindingManagement && (_state?.State != "CONFIRMING" || !HasCurrentRequestTarget);
    public bool ScreenOccupied => _state?.Error == "BINDING_OCCUPIED";
    public bool ShowReplacementRequest => NpepConnectionPresentation.CanOfferReplacement(_state);
    public bool CanRequestReplacement => Available && ShowReplacementRequest;
    internal (string? Origin, string Instance, string Epoch, string? Binding, string? Device)? ReplacementTarget =>
        ShowReplacementRequest ? (_state!.Origin, Text(_state.Server, "serverInstanceId"), Text(_state.Server, "deploymentEpoch"),
            _state.RequestedScreenBindingId, _state.RequestedDeviceName) : null;
    public string RequestedScreenLabel => string.IsNullOrWhiteSpace(_state?.RequestedScreenName)
        ? _state?.RequestedScreenBindingId ?? "" : _state.RequestedScreenName;
    public string RequestedDeviceName => _state?.RequestedDeviceName ?? "";
    public bool ReplacementCandidate => _state is { PairingSource: "REPLACEMENT", State: "CREATING" or "PENDING" or "APPROVED" or "CONFIRMING" };
    private bool RequestInvalidated => _state?.Error is "PAIRING_EXPIRED" or "PAIRING_CANCELLED" or "PAIRING_CODE_UNAVAILABLE"
        or "BINDING_CHANGED" or "INSTANCE_MISMATCH" or "PREAUTHORIZATION_CHANGED" or "APPROVER_NO_LONGER_AUTHORIZED";
    public bool ShowRequestExpiry => !RequestInvalidated && !ShowCode && RequestExpiry.Length > 0;
    public bool ShowCompanionTools => !_admissionReplyUnconfirmed && !SchoolVerified &&
        _state?.State is not ("CREATING" or "PENDING" or "APPROVED" or "CONFIRMING");
    public string CurrentRequestTarget
    {
        get
        {
            if (_state is not { State: "CREATING" or "PENDING" or "APPROVED" or "CONFIRMING" }) return "";
            if (RequestedScreenLabel is { Length: > 0 } label) return label;
            if (Text(_state.Approval, "screenBindingId") is not { Length: > 0 } id) return "";
            string screen = Text(_state.Approval, "screenBindingName");
            return string.Join(" · ", new[] { Text(_state.Approval, "schoolName"), Text(_state.Approval, "administrativeClassName"),
                screen.Length == 0 ? id : screen }.Where(value => value.Length > 0));
        }
    }
    public bool HasCurrentRequestTarget => CurrentRequestTarget.Length > 0;
    public bool ShowRequestSummary => !ShowReplacementRequest && !ShowConfirm && (HasCurrentRequestTarget || ShowRequestExpiry);
    public string ConfirmLabel => ReplacementCandidate ? "确认换机" : "确认连接";
    public bool ShowConnectionAdvice => _state is null || _feedback is not null || _state.Error is not null ||
        _state.ReportingPaused || (!ShowCreate && _state.Connection != "ONLINE") || _state.State == "STORE_UNAVAILABLE";
    public bool ShowCode => !RequestInvalidated && _state is { State: "PENDING", PairingSource: not ("SCREEN" or "REPLACEMENT") }
        && !string.IsNullOrWhiteSpace(PairingCode);
    public bool ShowBinding => _state?.Approval is not null;
    public bool ShowConfirm => _state?.State == "APPROVED";
    public bool ShowActive => HasPairing;
    public bool ShowBindingManagement => NpepConnectionPresentation.IsBindingState(_state);
    // Read-only polling must not disable a focused input while the user is typing.
    public bool CanEdit => !_mutating && (_state is null || _state.State == "UNPAIRED" && (!_state.Busy ||
        _lookupInHost is { } lookup && _state.OperationId == lookup));
    public bool CanReviewBinding => !_mutating && _state is { Busy: false } && ShowConfirm &&
        !(ReplacementCandidate && _state.Error is "PAIRING_CANCELLED" or "PAIRING_EXPIRED" or "APPROVER_NO_LONGER_AUTHORIZED" or "PREAUTHORIZATION_CHANGED" or "BINDING_CHANGED");
    public bool CanInspect => Available && CanEdit && NpepContract.Valid(new("inspect", 0, Origin.Trim()));
    private bool HasCatalogueProvider => ShowServer && NpepContract.Valid(new("inspect", 0, Origin.Trim())) && Uri.TryCreate(Origin.Trim(), UriKind.Absolute, out var origin) &&
        origin.GetLeftPart(UriPartial.Authority) == _state!.Origin;
    public bool CanPair => Available && CanEdit && ServerConfirmed && HasCatalogueProvider && _state!.Server is { } server &&
        NpepContract.Valid(new("pair", _state.Revision, Origin.Trim(), DeviceName.Trim(), Text(server, "serverInstanceId"), Text(server, "deploymentEpoch")));
    public bool CanConfirm => Available && CanReviewBinding && BindingConfirmed &&
        NpepContract.Valid(new("confirm", _state!.Revision, ApprovalId: Text(_state.Approval, "approvalId")));
    private string NormalizedCode => UserCode.Replace("-", "").Replace(" ", "").ToUpperInvariant();
    public bool CanClaim => CanPair && NpepContract.Valid(new("claim", _state!.Revision, Origin.Trim(), DeviceName.Trim(),
        Text(_state.Server, "serverInstanceId"), Text(_state.Server, "deploymentEpoch"), UserCode: NormalizedCode));
    public sealed record ClassChoice(string Id, string Name)
    {
        public bool? Preauthorized { get; init; }
        public string School { get; init; } = "";
        public string Class { get; init; } = "";
        public string Screen { get; init; } = "";
        public string Classroom => string.Join(" · ", new[] { School, Class }.Where(value => value.Length > 0));
    }
    public IReadOnlyList<ClassChoice> Classes => _classes;
    public bool HasClasses => Classes.Count > 0;
    private JsonObject? ProviderCatalogue => HasCatalogueProvider ? _state?.Catalogue : null;
    public bool ShowClassLookup => Flag(ProviderCatalogue, "supportsLookup");
    public bool CanEditClassCatalogue => HasCatalogueProvider && CanEdit && ServerConfirmed;
    public bool ShowQuickCatalogueAction => HasCatalogueProvider && (_catalogueView != CatalogueView.Quick || HasLookupScope(ProviderCatalogue));
    public bool CanRestoreQuickCatalogue => CanInspect && CanEditClassCatalogue;
    public bool CanFindClass => Available && CanEditClassCatalogue && ShowClassLookup &&
        NpepContract.Valid(LookupCommand(new(SchoolQuery.Trim(), ClassQuery.Trim(), null)));
    public bool ShowPreviousClassPage => _lookupCursors.Count > 1;
    public bool CanFindPreviousClassPage => Available && CanEditClassCatalogue && ShowClassLookup && ShowPreviousClassPage;
    public bool ShowNextClassPage => NextClassCursor is not null;
    public bool CanFindNextClassPage => Available && CanEditClassCatalogue && ShowClassLookup && NextClassCursor is not null;
    public bool ShowRetryClassPage => _lookupFailure is not null && _lookupPage is not null;
    public bool CanRetryClassPage => Available && CanEditClassCatalogue && ShowClassLookup && ShowRetryClassPage;
    public string SchoolQuery { get => _schoolQuery; set => EditLookup(ref _schoolQuery, value); }
    public string ClassQuery { get => _classQuery; set => EditLookup(ref _classQuery, value); }
    private string? NextClassCursor => _lookupReady && _lookupPage == ReadLookupPage(ProviderCatalogue) &&
        Text(ProviderCatalogue, "nextCursor") is { Length: > 0 } next && !_lookupCursors.Contains(next) ? next : null;
    public string ClassCatalogueHint
    {
        get
        {
            if (!HasCatalogueProvider) return "";
            if (_catalogueView == CatalogueView.Editing) return "填写学校与班级的完整名称或代码，再查找并选择大屏。";
            if (_catalogueView == CatalogueView.Lookup)
            {
                if (_lookupFailure is { } failure) return failure;
                if ((_working || _lookupInHost is not null) && !_lookupReady) return "正在查找班级大屏…";
                if (!_lookupReady) return "请查找班级大屏。";
                return HasClasses ? $"本页找到 {Classes.Count} 台大屏，请核对后手动选择。" : "本页没有符合条件的大屏，请核对学校和班级的全称或代码。";
            }
            if (HasLookupScope(ProviderCatalogue)) return "可重新查找，或返回快速列表。";
            if (ProviderCatalogue is not null && !HasClasses && !ShowClassLookup)
                return "学校服务暂未列出可选大屏。请创建配对码并联系学校管理员审批。";
            if (!Flag(ProviderCatalogue, "truncated")) return "";
            return ShowClassLookup ? "快速列表只显示部分大屏。请用下方精确查找定位其他班级。"
                : "快速列表只显示部分大屏。若找不到本班，请联系学校管理员升级学校服务。";
        }
    }

    internal void LeaveClassSelection()
    {
        ResetClassSelection();
        _bindingConfirmed = false;
        Changed();
    }

    private void ResetClassSelection()
    {
        _catalogueView = CatalogueView.Quick;
        _schoolQuery = _classQuery = "";
        ResetLookupPages();
    }

    private void EditLookup(ref string field, string value)
    {
        if (field == value) return;
        field = value;
        _catalogueView = CatalogueView.Editing;
        ResetLookupPages();
        Changed();
    }

    private void ResetLookupPages()
    {
        _lookupCursors.Clear();
        _lookupPage = null;
        _lookupReady = false;
        _lookupFailure = null;
        ClearClassCatalogue();
    }

    private void ClearClassCatalogue()
    {
        ClassSelectionRevision++;
        _catalogueSeen = null;
        _classes = [];
    }

    public Task<bool> FindClassAsync() => CanFindClass ? ReadClassPageAsync(new(SchoolQuery.Trim(), ClassQuery.Trim(), null)) : Task.FromResult(false);

    public Task<bool> FindPreviousClassPageAsync() => CanFindPreviousClassPage && _lookupPage is { } page
        ? ReadClassPageAsync(page with { After = _lookupCursors[^2] }) : Task.FromResult(false);

    public Task<bool> FindNextClassPageAsync() => CanFindNextClassPage && _lookupPage is { } page && NextClassCursor is { } cursor
        ? ReadClassPageAsync(page with { After = cursor }) : Task.FromResult(false);

    public Task<bool> RetryClassPageAsync() => CanRetryClassPage && _lookupPage is { } page ? ReadClassPageAsync(page) : Task.FromResult(false);

    private Task<bool> ReadClassPageAsync(LookupPage page)
    {
        var command = LookupCommand(page);
        if (!NpepContract.Valid(command)) return Task.FromResult(false);
        int savedPage = _lookupCursors.IndexOf(page.After);
        if (savedPage < 0) _lookupCursors.Add(page.After);
        else _lookupCursors.RemoveRange(savedPage + 1, _lookupCursors.Count - savedPage - 1);
        _catalogueView = CatalogueView.Lookup;
        _lookupPage = page;
        _lookupReady = false;
        _lookupFailure = null;
        ClearClassCatalogue();
        return RunAsync(command, ClassSelectionRevision);
    }

    private NpepCommand LookupCommand(LookupPage page) => new("find-class", _state!.Revision, Origin.Trim(),
        ServerInstanceId: Text(_state.Server, "serverInstanceId"), DeploymentEpoch: Text(_state.Server, "deploymentEpoch"),
        SchoolQuery: page.School, ClassQuery: page.Class, CatalogueAfter: page.After);

    private static bool Flag(JsonObject? value, string key) => value?[key] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) && enabled;

    private static bool HasLookupScope(JsonObject? value) => value?["schoolQuery"] is not null || value?["classQuery"] is not null || value?["after"] is not null;

    private static LookupPage? ReadLookupPage(JsonObject? value) =>
        Text(value, "schoolQuery") is { Length: > 0 } school && Text(value, "classQuery") is { Length: > 0 } @class
            ? new(school, @class, Text(value, "after") is { Length: > 0 } after ? after : null) : null;

    private void UpdateCatalogue()
    {
        var catalogue = ProviderCatalogue;
        var page = ReadLookupPage(catalogue);
        if (_catalogueView == CatalogueView.Lookup && _lookupReady && _lookupPage != page)
        {
            _lookupReady = false;
            _lookupFailure = "后台目录已变化，请重新查找。";
        }
        bool matches = _catalogueView == CatalogueView.Quick && !HasLookupScope(catalogue) ||
            _catalogueView == CatalogueView.Lookup && _lookupReady && _lookupPage == page;
        string? serialized = matches ? catalogue?.ToJsonString() : null;
        if (serialized == _catalogueSeen) return;
        ClassSelectionRevision++;
        _catalogueSeen = serialized;
        if (!matches || catalogue?["items"] is not JsonArray items) { _classes = []; return; }

        var choices = items.OfType<JsonObject>().Where(row => Text(row, "screenBindingId").Length > 0)
            .Select(CatalogueChoice).DistinctBy(row => row.Id).ToArray();
        var duplicateLabels = choices.GroupBy(row => row.Name).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        _classes = choices.Select(row => duplicateLabels.Contains(row.Name) ? row with { Name = $"{row.Name}（大屏编号 {row.Id}）" } : row).ToArray();
    }

    private static ClassChoice CatalogueChoice(JsonObject row)
    {
        string WithCode(string key, string codeKey) => Text(row, codeKey) is { Length: > 0 } code ? $"{Text(row, key)}（{code}）" : Text(row, key);
        var grade = Text(row, "gradeName");
        var classLabel = WithCode("className", "classCode");
        if (grade.Length > 0 && !classLabel.StartsWith(grade, StringComparison.Ordinal)) classLabel = $"{grade} / {classLabel}";
        string id = Text(row, "screenBindingId"), school = WithCode("schoolName", "schoolCode"), screen = Text(row, "screenName");
        return new(id, string.Join(" · ", new[] { school, classLabel, screen }.Where(value => value.Length > 0)))
        {
            School = school, Class = classLabel, Screen = screen.Length == 0 ? id : screen,
            Preauthorized = row["preauthorized"] is JsonValue flag && flag.TryGetValue<bool>(out var enabled) ? enabled : null
        };
    }
    public Task<bool> ConnectClassAsync(string? binding,string? secret)
    {
        if(!CanPair || binding is null || !Classes.Any(x=>x.Id==binding))return Task.FromResult(false);
        var c=new NpepCommand(secret is null?"apply-class":"password-class",_state!.Revision,Origin.Trim(),DeviceName.Trim(),
            Text(_state.Server,"serverInstanceId"),Text(_state.Server,"deploymentEpoch"),ScreenBindingId:binding,ManagementSecret:secret);
        return NpepContract.Valid(c)?RunAsync(c):Task.FromResult(false);
    }
    public Task<bool> RequestReplacementAsync(string secret)
    {
        if (!CanRequestReplacement || ReplacementTarget is not { } target) return Task.FromResult(false);
        var command = new NpepCommand("replacement-class", _state!.Revision, target.Origin, target.Device,
            target.Instance, target.Epoch, ScreenBindingId: target.Binding, ManagementSecret: secret);
        return NpepContract.Valid(command) ? RunAsync(command) : Task.FromResult(false);
    }
    public bool ShowRecover => !(_state is { State: "CREATING", PairingSource: "REPLACEMENT", Error: "MANAGEMENT_SECRET_INVALID" }) &&
        !(_state is { PairingSource: "REPLACEMENT", State: "PENDING", Error: "PAIRING_CANCELLED" or "PAIRING_EXPIRED" }) &&
        (_state?.State is "CREATING" or "CONFIRMING" || _state?.State is "PENDING" or "ACTIVE" && _state.Connection == "STOPPED");
    public bool CanRecover => Available && ShowRecover;
    public bool CanPause => Available && ShowActive;
    public bool ShowUnpair => _state is not null && _state.State is not ("UNPAIRED" or "STORE_UNAVAILABLE");
    public bool CanUnpair => Available && ShowUnpair;

    // A read-only poll temporarily disables submission, but does not change the reviewed target.
    internal sealed record RemovalTarget(long Revision, string State, string Origin, string Provider, string Binding, string Pairing,
        string? Source, string? Screen, string? Device, string Label);
    internal RemovalTarget? Removal => !_mutating && ShowUnpair && _state is { Busy: false } state
        ? new(state.Revision, state.State, BoundOrigin, ServerIdentity, BindingIdentity, Text(state.Pairing, "pairingId"),
            state.PairingSource, state.RequestedScreenBindingId, state.RequestedDeviceName, RemovalLabel) : null;
    internal string RemovalLabel => _state?.Approval is { } approval
        ? string.Join(" · ", new[] { "schoolName", "administrativeClassName", "screenBindingName" }
            .Select(key => Text(approval, key)).Where(value => !string.IsNullOrWhiteSpace(value)))
        : CurrentRequestTarget;

    public string ServiceChangeHint => _state?.State is "PENDING" or "APPROVED" or "CREATING"
        ? "更换学校服务前，请先取消当前申请，再核对新地址。"
        : HasPairing ? "暂停互联会保留配对，可手动恢复。更换学校服务前需先解除绑定。"
        : "更换学校服务前，请先核实当前连接状态。";
    public bool ShowChangeProvider => ShowUnpair && !string.IsNullOrEmpty(BoundOrigin);
    public string RecoverLabel => ScreenOccupied ? "重试原接入申请" :
        _state is { PairingSource: "REPLACEMENT", State: "CONFIRMING" } ? "核实交接结果" :
        HasPairing ? "重新连接" : "恢复未完成操作";
    public string PauseLabel => _state?.ReportingPaused == true ? "恢复互联" : "暂停互联";
    public bool CancellingReplacement => ReplacementCandidate && _state?.State != "CONFIRMING";
    public string UnpairLabel => CancellingReplacement ? "取消本次换机申请" :
        _state?.State is "PENDING" or "APPROVED" or "CREATING" ? "取消配对申请" : "解除绑定";
    public string Stage => _state?.State switch
    {
        "CREATING" or "PENDING" or "APPROVED" or "CONFIRMING" when ReplacementCandidate => "教室大屏换机",
        "UNPAIRED" => "接入教室 · 核对学校服务", "CREATING" or "PENDING" => _state.PairingSource == "SCREEN" ? "接入教室 · 读取学校预授权" : "接入教室 · 配对申请",
        "APPROVED" or "CONFIRMING" => "接入教室 · 确认归属", "ACTIVE" => "已完成配对",
        _ => "连接学校 · 等待检查"
    };
    public string Title => NpepConnectionPresentation.Title(_state);
    public string Message => _feedback ?? (ShowBindingManagement || ScreenOccupied || ReplacementCandidate ? "" :
        _state?.Message ?? "暂时无法读取后台状态，请在连接恢复后重新检查。");
    public string Error => NpepConnectionPresentation.Cause(ShowBindingManagement ? _state?.Error : _feedbackCode ?? _state?.Error, _state);
    public string NextAction => NpepConnectionPresentation.NextAction(_state, _feedbackCode);
    public string TechnicalDetails => NpepConnectionPresentation.Details(_state, _feedbackCode, _feedbackRequestId, _feedback) +
        (RequestExpiry.Length == 0 ? "" : $"\n服务器返回的截止时间：{RequestExpiry}");
    public bool HasConfirmedReceipt => !_admissionReplyUnconfirmed && NpepConnectionPresentation.HasConfirmedReceipt(_state);
    public string CredentialExpiry => NpepConnectionPresentation.CredentialExpiry(_state, DateTimeOffset.Now).Detail;
    public string Receipt => NpepConnectionPresentation.Receipt(_state);
    public string BoundSchool => BindingField("schoolName");
    public string BoundClass => BindingField("administrativeClassName");
    public string BoundScreen => BindingField("screenBindingName");
    private string BindingField(string field) => Text(_state?.Approval, field) is { Length: > 0 } value ? value : "暂无记录";
    public string ServerIdentity => _state?.Server is null ? "" : $"地址：{_state.Origin}\n实例：{Text(_state.Server, "serverInstanceId")}\n部署标识：{Text(_state.Server, "deploymentEpoch")}";
    public string PairingCode => Text(_state?.Pairing, "userCode");
    // Status revisions also change during ordinary polling. Only the actual application owns the copy receipt.
    internal readonly record struct CopyTarget(string Origin, string Instance, string Epoch, string? Source, string Id, string Code);
    internal CopyTarget? PairingCopyTarget => ShowCode ? new(BoundOrigin, Text(_state?.Server, "serverInstanceId"),
        Text(_state?.Server, "deploymentEpoch"), _state?.PairingSource, Text(_state?.Pairing, "pairingId"), PairingCode) : null;

    private string RequestExpiry => _state is { State: "PENDING" or "APPROVED" } ? Text(_state.Pairing, "expiresAt") : "";
    public string Expiry => FormatExpiry(RequestExpiry, ReplacementCandidate, TimeZoneInfo.Local);
    private static readonly string[] ExpiryFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];
    internal static string FormatExpiry(string raw, bool replacement, TimeZoneInfo zone)
    {
        string label = replacement ? "换机申请截止时间" : "配对截止时间";
        if (string.IsNullOrWhiteSpace(raw)) return $"{label}待确认";
        if (!DateTimeOffset.TryParseExact(raw, ExpiryFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
            return $"{label}无法识别，请在「故障排查」中核对。";
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return FormattableString.Invariant($"{label}  {local:yyyy-MM-dd HH:mm:ss}（本机 UTC{local:zzz}）");
    }
    public string Binding => $"学校：{Text(_state?.Approval, "schoolName")}\n班级：{Text(_state?.Approval, "administrativeClassName")}\n大屏：{Text(_state?.Approval, "screenBindingName")}";
    public string BoundOrigin => _state?.Origin ?? "";
    public string BindingIdentity => $"学校：{Text(_state?.Approval, "schoolId")}\n班级：{Text(_state?.Approval, "administrativeClassId")}\n大屏：{Text(_state?.Approval, "screenBindingId")}\n批准编号：{Text(_state?.Approval, "approvalId")}";

    private void Apply(HostResponse response, NpepCommand? command)
    {
        var previousState = _state?.State;
        _state = response.Npep;
        if (_state is not null) _admissionReplyUnconfirmed = false;
        else _admissionReplyUnconfirmed |= IsAdmissionCommand(command);
        if (_state?.State is "APPROVED" or "ACTIVE") _userCode = "";
        (string?, string, string)? provider = _state?.Server is { } identity
            ? (_state.Origin, Text(identity, "serverInstanceId"), Text(identity, "deploymentEpoch")) : null;
        string? server = _state?.Server?.ToJsonString();
        string? approval = _state?.Approval?.ToJsonString();
        if (previousState != _state?.State || provider != _providerSeen || approval != _approvalSeen)
            BindingChanged?.Invoke();
        if (provider != _providerSeen)
        {
            if (_providerSeen is not null) ResetProviderDrafts();
            _providerSeen = provider;
        }
        if (server != _serverSeen)
        {
            _serverSeen = server;
            if (_serverConfirmed) ResetProviderDrafts();
        }
        if (approval != _approvalSeen) { _approvalSeen = approval; _bindingConfirmed = false; }
        if (!_originEdited && _state?.Origin is { } saved) _origin = saved;
        if (command is null && response.Outcome == "Succeeded" && _state is { Busy: false } &&
            _pendingSchoolPreset is { } preset)
        {
            if (_state.State == "UNPAIRED" && string.IsNullOrEmpty(_state.Origin) &&
                !_originEdited && _origin.Length == 0 && _state.Server is null)
            {
                _origin = preset.BackendUrl;
                _originEdited = true;
                _appliedSchoolPreset = preset;
                ResetProviderDrafts();
                _pendingSchoolPreset = null;
            }
            else if (_state.State is "ACTIVE" or "CREATING" or "PENDING" or "APPROVED" or "CONFIRMING")
                _pendingSchoolPreset = null;
        }

        _feedback = response.Outcome == "Rejected" || response.Npep is null ? response.Message : null;
        _feedbackCode = _feedback is null ? null : response.ErrorCode;
        _feedbackRequestId = _feedbackCode is null ? null : response.RequestId;
        ObserveLookup(response, command);
        UpdateCatalogue();
        Changed();
    }

    private static bool IsAdmissionCommand(NpepCommand? command) => command?.Action is
        "apply-class" or "password-class" or "replacement-class" or "pair" or "claim" or "confirm" or "resume-create" or "recover";

    private void ObserveLookup(HostResponse response, NpepCommand? command)
    {
        if (command?.Action == "find-class" && _catalogueView == CatalogueView.Lookup)
        {
            if (response.Outcome == "Accepted" && _state is { Busy: true } && _state.OperationId == response.RequestId &&
                _lookupPage == ReadLookupPage(ProviderCatalogue))
            {
                _lookupInHost = response.RequestId;
                return;
            }
            CompleteLookup(response.Outcome is "Succeeded" or "Accepted", _feedback);
            return;
        }

        if (_lookupInHost is not { } operation || _state is { Busy: true } && _state.OperationId == operation) return;
        _lookupInHost = null;
        if (_catalogueView == CatalogueView.Lookup)
            CompleteLookup(_state?.OperationId == operation, _state?.OperationId == operation && _state.Error is not null ? _state.Message : null);
    }

    private void CompleteLookup(bool matchingOperation, string? failure)
    {
        _lookupReady = matchingOperation && _state is { Busy: false, Error: null } && _lookupPage == ReadLookupPage(ProviderCatalogue) &&
            ProviderCatalogue?["items"] is JsonArray;
        _lookupFailure = _lookupReady ? null : failure ?? "暂未取得本次查找结果，请重试。";
    }

    public Task<bool> RefreshAsync() => RunAsync(null);
    public async Task<JsonObject?> CollectDiagnosticsAsync(string appVersion, CancellationToken token = default)
    {
        if (lifetime.IsCancellationRequested || token.IsCancellationRequested || !await _gate.WaitAsync(0)) return null;
        _working = true; Changed();
        try
        {
            async Task<(HostResponse? Response, DateTimeOffset? At)> ReadAsync(string capability)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var response = await request(new(Protocol.Version, Guid.NewGuid(), capability), deadline.Token);
                    return (response, DateTimeOffset.UtcNow);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
                { return (null, null); }
            }
            var connection = await ReadAsync("npep.status");
            if (lifetime.IsCancellationRequested || token.IsCancellationRequested) return null;
            var history = connection.Response?.Outcome == "Succeeded" ? await ReadAsync("npep.diagnostics") : (Response: (HostResponse?)null, At: (DateTimeOffset?)null);
            if (lifetime.IsCancellationRequested || token.IsCancellationRequested) return null;
            var cache = await ReadAsync("host.cached-status");
            if (lifetime.IsCancellationRequested || token.IsCancellationRequested) return null;
            return NpepDiagnostics.Create(appVersion, DateTimeOffset.UtcNow, connection.Response, connection.At, cache.Response, cache.At, history.Response);
        }
        finally { _working = false; _gate.Release(); Changed(); }
    }
    public Task<bool> InspectAsync()
    {
        if (!CanInspect) return Task.FromResult(false);
        ResetClassSelection();
        return RunAsync(new("inspect", _state!.Revision, Origin.Trim()), ClassSelectionRevision);
    }
    public Task<bool> PairAsync() => CanPair ? RunAsync(new("pair", _state!.Revision, Origin.Trim(), DeviceName.Trim(),
        Text(_state.Server, "serverInstanceId"), Text(_state.Server, "deploymentEpoch"))) : Task.FromResult(false);
    public Task<bool> ClaimAsync() => CanClaim ? RunAsync(new("claim", _state!.Revision, Origin.Trim(), DeviceName.Trim(),
        Text(_state.Server, "serverInstanceId"), Text(_state.Server, "deploymentEpoch"), UserCode: NormalizedCode)) : Task.FromResult(false);
    public Task<bool> ConfirmAsync() => CanConfirm ? RunAsync(new("confirm", _state!.Revision, ApprovalId: Text(_state.Approval, "approvalId"))) : Task.FromResult(false);
    public Task<bool> PauseOrResumeAsync() => CanPause ? RunAsync(new(_state!.ReportingPaused ? "resume" : "pause", _state.Revision)) : Task.FromResult(false);
    public Task<bool> RecoverAsync() => CanRecover ? RunAsync(new(_state!.State switch
        { "CREATING" => "resume-create", "CONFIRMING" => "recover", "ACTIVE" => "resume", _ => "poll" }, _state.Revision)) : Task.FromResult(false);
    public Task<bool> UnpairAsync(long confirmedRevision)
    {
        if (!CanUnpair || confirmedRevision != _state!.Revision)
        {
            _feedback = "连接状态已变化，请重新核对后再取消申请或解绑。";
            _feedbackCode = "NpepStateChanged"; _feedbackRequestId = null;
            Changed(); return Task.FromResult(false);
        }
        return RunAsync(new("unpair", confirmedRevision));
    }

    private async Task<bool> RunAsync(NpepCommand? command, int? selectionRevision = null)
    {
        if (lifetime.IsCancellationRequested || !await _gate.WaitAsync(0)) return false;
        _working = true; _mutating = command is not null && command.Action != "find-class"; Changed();
        try
        {
            var pending = new HostRequest(Protocol.Version, Guid.NewGuid(), command is null ? "npep.status" : "npep.command", Npep: command);
            if (authorize is not null && Protocol.NoiseInterruption(pending))
            {
                var authorized = await authorize(pending);
                if (authorized is null)
                { _feedback = "未验证，定时监测和学校连接继续。"; _feedbackCode = null; _feedbackRequestId = null; return false; }
                pending = authorized;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var response = await request(pending, deadline.Token);
            if (lifetime.IsCancellationRequested || selectionRevision is int revision && revision != ClassSelectionRevision) return false;
            Apply(response, command);
            return response.Outcome is "Succeeded" or "Accepted" && (command?.Action != "find-class" || _lookupReady || _lookupInHost is not null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
        {
            if (lifetime.IsCancellationRequested || selectionRevision is int revision && revision != ClassSelectionRevision) return false;
            // A lost mutation response is ambiguous. Disable mutations until a fresh Host snapshot resolves it.
            _admissionReplyUnconfirmed |= IsAdmissionCommand(command);
            _state = null; _serverConfirmed = _bindingConfirmed = false;
            BindingChanged?.Invoke();
            ClearClassCatalogue();
            _lookupReady = false;
            _lookupInHost = null;
            _feedback = command?.Action is null or "inspect" or "find-class" ? "后台暂不可用，请重新检查。"
                : "未收到后台确认。操作可能已受理，请刷新状态后继续，勿重复创建申请。";
            if (command?.Action == "find-class") _lookupFailure = _feedback;
            _feedbackCode = "HOST_UNAVAILABLE"; _feedbackRequestId = null;
            Changed(); return false;
        }
        finally { _working = _mutating = false; _gate.Release(); Changed(); }
    }
}
