namespace Whisparrot.Core;

/// <summary>
/// ローカル診断の一行（設計 §4 の許可リスト）。本文・文脈・音声・クリップボード内容・ウィンドウ名・パス・例外の自由文は持てない型にしてある。
/// <c>reason</c> は書き出す側が <see cref="RecoveryCodes.Normalize"/> で固定コードへ寄せる。
/// </summary>
public sealed record DiagnosticEntry(
    string Component,
    string SessionId,
    long ElapsedMs,
    string Stage,
    string Outcome,
    string? Reason = null,
    int? Seq = null,
    int? Attempt = null,
    string? Effect = null,
    string? Route = null,
    string? DeadlineKind = null,
    long? BudgetMs = null,
    long? StageMs = null,
    int? QueueDepth = null,
    int? OsError = null);

/// <summary>診断ログの出力先。実装は呼び出し元を塞がず、書き込み不可でも例外を投げない。</summary>
public interface IDiagnosticLog
{
    void Write(DiagnosticEntry entry);
}

public sealed class NullDiagnosticLog : IDiagnosticLog
{
    public static readonly NullDiagnosticLog Instance = new();
    public void Write(DiagnosticEntry entry) { }
}
