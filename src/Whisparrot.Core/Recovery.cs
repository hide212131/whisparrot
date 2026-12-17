namespace Whisparrot.Core;

/// <summary>
/// 確定済み本文が入力先へ届いたかの判断（docs/design-reliability.md §1）。
/// <see cref="Applied"/> は文書編集 API の確定応答か、利用者による反映確認だけ。Windows への送出は成功でも <see cref="Unconfirmed"/> に留まる。
/// </summary>
public enum DeliveryEffect
{
    /// <summary>送出前に拒否された・期限切れ・対象消失など。本文は入力先に入っていない。</summary>
    NotApplied,

    /// <summary>Windows へ操作を送出した、部分送出の可能性がある、または応答が失われた。</summary>
    Unconfirmed,

    /// <summary>確認済み。</summary>
    Applied,
}

/// <summary>単体の理由コード（設計 §1）。ログの <c>reason</c> にそのまま使う。Hane 文書連携由来の追加コードは末尾。</summary>
public static class RecoveryCodes
{
    public const string TargetMissing = "target_missing";
    public const string TargetChanged = "target_changed";
    public const string TargetNotEditable = "target_not_editable";
    public const string RouteUnavailable = "route_unavailable";
    public const string ModifierTimeout = "modifier_timeout";
    public const string ClipboardBusy = "clipboard_busy";
    public const string ClipboardWriteFailed = "clipboard_write_failed";
    public const string PasteTimeout = "paste_timeout";
    public const string PasteSendFailed = "paste_send_failed";
    public const string KeySendFailed = "key_send_failed";
    public const string OutputDeadline = "output_deadline";
    public const string RetryDeadline = "retry_deadline";
    public const string DeliveryUnconfirmed = "delivery_unconfirmed";
    public const string ClipboardRestoreFailed = "clipboard_restore_failed";
    public const string InternalError = "internal_error";

    // 既存の Hane 文書連携・ストリーミング停止から回収へ渡すときの理由（設計 §1 は拒否理由と適用効果を両方保持する）。
    public const string HaneRejected = "hane_rejected";
    public const string HaneUnconfirmed = "hane_unconfirmed";
    public const string PolishNotApplied = "polish_not_applied";
    public const string AutoStopped = "auto_stopped";

    // 単体の連続認識（Nemotron）。フォールバック・障害・遅れ・音声欠落を診断ログに固定コードで残す（本文・パス・例外の自由文は含めない）。
    public const string NemotronModelMissing = "nemotron_model_missing";
    public const string NemotronModelInvalid = "nemotron_model_invalid";
    public const string NemotronModelDownloading = "nemotron_model_downloading";
    public const string NemotronWorkerMissing = "nemotron_worker_missing";
    public const string NemotronWorkerFailed = "nemotron_worker_failed";
    public const string NemotronHaneLinked = "nemotron_hane_linked";
    // 単体の連続認識（Haas）。理由コードは固定文字列だけで、本文・パス・例外の自由文は含めない（Haas 設計 §7）。
    public const string HaasRuntimeMissing = "haas_runtime_missing";
    public const string HaasRuntimeInvalid = "haas_runtime_invalid";
    public const string HaasRuntimeExtractFailed = "haas_runtime_extract_failed";
    public const string HaasModelMissing = "haas_model_missing";
    public const string HaasModelInvalid = "haas_model_invalid";
    public const string HaasModelDownloading = "haas_model_downloading";
    public const string HaasWorkerStartFailed = "haas_worker_start_failed";
    public const string HaasNotReady = "haas_not_ready";
    public const string HaasDecodeTimeout = "haas_decode_timeout";
    public const string HaasDecodeFailed = "haas_decode_failed";
    public const string HaasWorkerExit = "haas_worker_exit";
    public const string HaasProtocolError = "haas_protocol_error";
    public const string HaasQueueFull = "haas_queue_full";
    public const string HaasHaneLinked = "haas_hane_linked";
    public const string HaasMemoryInsufficient = "haas_memory_insufficient";
    public const string RecognitionBehind = "recognition_behind";
    public const string AudioLost = "audio_lost";

    // エンジンモード（voice/1）の診断。Hane へは送らず、固定コードでローカル診断ログにだけ残す（設計 B §2・§3）。
    public const string EngineBusy = "engine_busy";
    public const string RecognitionUnavailable = "recognition_unavailable";
    public const string RecognitionQueueDeadline = "recognition_queue_deadline";
    public const string RecognitionRunDeadline = "recognition_run_deadline";
    public const string PolishQueueDeadline = "polish_queue_deadline";
    public const string PolishRunDeadline = "polish_run_deadline";
    public const string DrainDeadline = "drain_deadline";
    public const string PolishCutoff = "polish_cutoff";
    public const string RawTooLarge = "raw_too_large";
    public const string PolishTooLarge = "polish_too_large";
    public const string SegmentLimit = "segment_limit";
    public const string HelloRejected = "hello_rejected";
    public const string HelloTimeout = "hello_timeout";
    public const string ServerMismatch = "server_mismatch";
    public const string ConnectFailed = "connect_failed";
    public const string ProtocolRejected = "protocol_rejected";
    public const string SessionActive = "session_active";
    public const string UnknownSession = "unknown_session";
    public const string WriteDeadline = "write_deadline";
    public const string ConnectionLost = "connection_lost";
    public const string EventsUnsent = "events_unsent";

    public const string Unknown = "unknown_code";

    private static readonly HashSet<string> Known =
    [
        TargetMissing, TargetChanged, TargetNotEditable, RouteUnavailable, ModifierTimeout, ClipboardBusy, ClipboardWriteFailed,
        PasteTimeout, PasteSendFailed, KeySendFailed, OutputDeadline, RetryDeadline, DeliveryUnconfirmed, ClipboardRestoreFailed, InternalError,
        HaneRejected, HaneUnconfirmed, PolishNotApplied, AutoStopped,
        NemotronModelMissing, NemotronModelInvalid, NemotronModelDownloading, NemotronWorkerMissing, NemotronWorkerFailed, NemotronHaneLinked,
        HaasRuntimeMissing, HaasRuntimeInvalid, HaasRuntimeExtractFailed, HaasModelMissing, HaasModelInvalid, HaasModelDownloading,
        HaasWorkerStartFailed, HaasNotReady, HaasDecodeTimeout, HaasDecodeFailed, HaasWorkerExit, HaasProtocolError, HaasQueueFull, HaasHaneLinked, HaasMemoryInsufficient,
        RecognitionBehind, AudioLost,
        EngineBusy, RecognitionUnavailable, RecognitionQueueDeadline, RecognitionRunDeadline, PolishQueueDeadline, PolishRunDeadline, DrainDeadline,
        PolishCutoff, RawTooLarge, PolishTooLarge, SegmentLimit, HelloRejected, HelloTimeout, ServerMismatch, ConnectFailed, ProtocolRejected,
        SessionActive, UnknownSession, WriteDeadline, ConnectionLost, EventsUnsent,
        // voice/1 の理由コード（VoiceCodes）。エンジンの失敗記録にそのまま使う。
        VoiceCodes.MicrophoneUnavailable, VoiceCodes.MicrophoneLost, VoiceCodes.Timeout, VoiceCodes.Overloaded, VoiceCodes.RecognitionFailed,
        VoiceCodes.PolishFailed, VoiceCodes.EngineFailed,
    ];

    /// <summary>未知の外部コード・自由文は <see cref="Unknown"/> に集約する（ログへ自由文を出さない）。</summary>
    public static string Normalize(string? code) => code is not null && Known.Contains(code) ? code : Unknown;

    public static bool IsKnown(string? code) => code is not null && Known.Contains(code);

    /// <summary>利用者向けの短い理由。固定文言だけで組み立てる。</summary>
    public static string Describe(string? code) => code switch
    {
        TargetMissing => "入力先が見つかりません",
        TargetChanged => "入力先が変わりました",
        TargetNotEditable => "入力先が編集できない状態です",
        RouteUnavailable => "入力方式を使えません",
        ModifierTimeout => "修飾キーが押されたままです",
        ClipboardBusy => "クリップボードを使えませんでした",
        ClipboardWriteFailed => "クリップボードへ設定できませんでした",
        PasteTimeout => "貼り付けが時間切れです",
        PasteSendFailed => "貼り付けを送れませんでした",
        KeySendFailed => "キー入力を送れませんでした",
        OutputDeadline => "入力待ちが時間切れです",
        RetryDeadline => "再投入の確認が時間切れです",
        DeliveryUnconfirmed => "入力できたか確認できません",
        ClipboardRestoreFailed => "クリップボードを復元できませんでした",
        HaneRejected => "Hane が入力を受け付けませんでした",
        HaneUnconfirmed => "Hane への入力結果を確認できません",
        PolishNotApplied => "整文結果は反映されていません（原文は文書にあります）",
        AutoStopped => "自動入力を止めました",
        NemotronModelMissing => "Nemotron のモデルが未取得です",
        NemotronModelInvalid => "Nemotron のモデルが壊れています",
        NemotronModelDownloading => "Nemotron のモデルを取得中です",
        NemotronWorkerMissing => "Nemotron の認識ワーカーが見つかりません",
        NemotronWorkerFailed => "Nemotron の認識ワーカーが使えません",
        NemotronHaneLinked => "Hane 連携中は Nemotron を使えません",
        HaasRuntimeMissing => "Haas のランタイムが見つかりません",
        HaasRuntimeInvalid => "Haas のランタイムの検証に失敗しました",
        HaasRuntimeExtractFailed => "Haas のランタイムを展開できませんでした",
        HaasModelMissing => "Haas のモデルが未取得です",
        HaasModelInvalid => "Haas のモデルが壊れています",
        HaasModelDownloading => "Haas のモデルを取得中です",
        HaasWorkerStartFailed => "Haas の認識ワーカーを起動できませんでした",
        HaasNotReady => "Haas の準備が間に合いませんでした",
        HaasDecodeTimeout => "Haas の認識が時間切れです",
        HaasDecodeFailed => "Haas の認識に失敗しました",
        HaasWorkerExit => "Haas の認識ワーカーが終了しました",
        HaasProtocolError => "Haas の認識ワーカーが不正な応答を返しました",
        HaasQueueFull => "Haas の認識待ちが上限に達しました",
        HaasHaneLinked => "Hane 連携中は Haas を使えません",
        HaasMemoryInsufficient => "Haas を準備するための空きメモリが足りません",
        RecognitionBehind => "認識が遅れています",
        AudioLost => "音声が欠けました",
        null => "",
        _ => "入力できませんでした",
    };

    /// <summary>投入結果を回収の効果・理由へ分類する。失敗の既定は未適用。送出の可能性（<see cref="InjectResult.EffectUnknown"/>）があれば未確認。</summary>
    internal static (DeliveryEffect Effect, string? Reason) Classify(InjectResult r)
    {
        if (r.Outcome == InjectOutcome.Success) return (DeliveryEffect.Unconfirmed, null);
        if (r.Reason == ClipboardRestoreFailed) return (DeliveryEffect.Unconfirmed, ClipboardRestoreFailed); // 貼り付けは送出済み。復元失敗は付随結果
        if (r.EffectUnknown) return (DeliveryEffect.Unconfirmed, IsKnown(r.Reason) ? r.Reason : DeliveryUnconfirmed);
        return (DeliveryEffect.NotApplied, IsKnown(r.Reason) ? r.Reason : InternalError);
    }
}

/// <summary>回収の一区間。本文はメモリ限りで、ログ・診断に出さない。</summary>
/// <param name="InDocument">原文はすでに文書にあり、この本文は整文の差し替えだけが反映されなかったもの（コピーだけを勧める）。</param>
public sealed record RecoverySegment(int Seq, string Text, DeliveryEffect Effect, string? Reason, bool InDocument = false)
{
    /// <summary>通常の送出（Windows へ入力操作を送った）。問題は観測していないが、反映は確認していない。</summary>
    public bool IsPlainSent => Effect == DeliveryEffect.Unconfirmed && Reason is null;

    /// <summary>未解決として次の録音を止める区間。通常送出・確認済み・整文だけの未反映は止めない。</summary>
    public bool IsBlocking => !InDocument && !IsPlainSent && Effect != DeliveryEffect.Applied;

    public override string ToString() => $"RecoverySegment({Seq}, {Effect}, {Text.Length} chars)";
}

public enum ReinjectPhase { None, AwaitingTarget, Sending }

/// <summary>
/// 現在の回収データの不変スナップショット（UI 用）。<see cref="RecordingId"/> の録音の区間を連番順に持つ。
/// 複数の録音に未解決があれば、止めている録音を優先して表示し、残りは <see cref="OtherGroups"/> に数える。
/// </summary>
public sealed record RecoveryView(
    long RecordingId,
    IReadOnlyList<RecoverySegment> Segments,
    int UnrecognizedCount,
    ReinjectPhase Reinject,
    int Attempt,
    bool CopyBlocked,
    int OtherGroups)
{
    public bool Blocking => Segments.Any(s => s.IsBlocking);

    /// <summary>通常送出だけの直後（「入力操作を送りました」の短い表示）。</summary>
    public bool OnlyPlainSent => Segments.Count > 0 && Segments.All(s => s.IsPlainSent);

    public bool HasUnresolved => Segments.Any(s => s.Effect != DeliveryEffect.Applied && !s.IsPlainSent);

    public IReadOnlyList<RecoverySegment> Unsent => Segments.Where(s => s.Effect == DeliveryEffect.NotApplied).ToArray();

    public IReadOnlyList<RecoverySegment> SentUnconfirmed => Segments.Where(s => s.Effect == DeliveryEffect.Unconfirmed).ToArray();

    /// <summary>コピー・再投入の対象本文。未投入分を対象にし、<paramref name="includeSent"/> のときだけ送出済み・未確認分を足す。既存の区間連結規則で連番順に連結する。</summary>
    public string CopyText(bool includeSent)
    {
        var sb = new System.Text.StringBuilder();
        char? last = null;
        foreach (var s in Segments.OrderBy(x => x.Seq))
        {
            if (s.Effect == DeliveryEffect.Applied) continue;
            if (s.Effect == DeliveryEffect.Unconfirmed && !includeSent) continue;
            if (s.Text.Length == 0) continue;
            sb.Append(SegmentJoin.Separator(last, s.Text)).Append(s.Text);
            last = s.Text[^1];
        }
        return sb.ToString();
    }

    /// <summary>既定のコピー本文。未投入分があればそれだけ、なければ（確認できないものしかないので）送出済み分も含める。</summary>
    public string DefaultCopyText => Unsent.Count > 0 ? CopyText(false) : CopyText(true);
}
