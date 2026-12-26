using NPEduTools.Contracts;
namespace NPEduTools.Core;
public static class StudyExitNotice
{
    public const string Translations="Illegally circumventing oversight\n監督を違法に回避する\nContourner illégalement la supervision\nDie Aufsicht rechtswidrig umgehen\n非法规避监管\nEludir ilegalmente la supervisión\nEludere illegalmente la supervisione\n감독을 불법적으로 회피하다\nНезаконно обходить надзор\nContornar ilegalmente a supervisão";
    public const string Privacy = "画面仅限本校 OWNER 和第二管理员查看。\n请勿将画面发布到公开网络。";

    public static (string Title, string Detail) Reason(StudyExitState state) => state.Reason switch
    {
        "Timeout" => ("验证超时", "未在规定时间内完成管理验证。"),
        "WrongPassword" => ("管理口令错误", "口令未通过验证，本次退出已取消。"),
        "ProcessRecovery" => ("定时监测已恢复", "自习程序曾异常中断，原因尚未确认。"),
        _ => ("退出验证未通过", "本次退出已取消。")
    };

    public static string Photo(StudyExitState state) => state.PhotoState switch
    {
        "Stored" => "已上传至学校管理后台",
        "Captured" => "已在本机加密保存，正在等待上传",
        "Capturing" => "正在拍摄，结果尚未确认",
        "Suppressed" => "本次未触发拍摄",
        "Failed" => "拍摄或上传失败",
        _ => "拍摄和上传状态尚未确认"
    };

    public static string Audit(StudyExitState state) => state.AuditState switch
    {
        "Stored" => "已上传至学校管理后台",
        "SavedLocal" when !string.IsNullOrEmpty(state.AuditError) => "已在本机保存，上传尚未确认",
        "SavedLocal" => "已在本机加密保存，正在等待上传",
        _ => "保存和上传状态尚未确认"
    };

    public static string Explanation(StudyExitState state)
    {
        var (title, detail) = Reason(state);
        string label = state.Reason == "ProcessRecovery" ? "异常恢复记录" : "退出验证记录";
        return $"{title}　{detail}\n摄像头画面　{Photo(state)}\n{label}　{Audit(state)}\n{Privacy}";
    }
}
