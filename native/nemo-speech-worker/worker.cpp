// nemo-speech-worker: NeMo-Speech.cpp の ASR C API を呼ぶ専用子プロセス（docs/design-nemotron-engine.md §1）。
// stdin/stdout を長さ付きバイナリフレームで使う。stdout はフレーム専用（ネイティブのログは stderr へ逃がす）。
// 音声と認識本文はログに出さない。stdin の EOF で終了する。
//
// フレーム: [u32 payloadLen][u8 type][u8 version][u16 0][u32 generation][u64 recordingId][payload]（little-endian、20 バイトヘッダ）
// 型と JSON の項目は src/Whisparrot.Infrastructure/Nemotron/NemotronProtocol.cs と同じ。
#include <windows.h>
#include <fcntl.h>
#include <io.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "nemo_speech/asr.h"

namespace {

constexpr uint8_t kVersion = 1;
constexpr uint32_t kMaxPayload = 128 * 1024;
constexpr size_t kMaxAudioSamples = 5120;
constexpr int kSampleRate = 16000;

enum Type : uint8_t {
    Hello = 1, Init = 2, Ready = 3, Begin = 4, Begun = 5, Audio = 6, Ack = 7, Partial = 8,
    Final = 9, Finish = 10, Ended = 11, Abort = 12, Error = 13,
};

HANDLE g_in = INVALID_HANDLE_VALUE;
HANDLE g_out = INVALID_HANDLE_VALUE;
uint32_t g_generation = 0;

using Clock = std::chrono::steady_clock;
int64_t us_since(Clock::time_point t) {
    return std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - t).count();
}

bool read_exact(void* buf, size_t n) {
    auto* p = static_cast<uint8_t*>(buf);
    while (n > 0) {
        DWORD got = 0;
        if (!ReadFile(g_in, p, static_cast<DWORD>(std::min<size_t>(n, 1 << 20)), &got, nullptr) || got == 0) return false;
        p += got;
        n -= got;
    }
    return true;
}

bool write_all(const void* buf, size_t n) {
    auto* p = static_cast<const uint8_t*>(buf);
    while (n > 0) {
        DWORD put = 0;
        if (!WriteFile(g_out, p, static_cast<DWORD>(n), &put, nullptr) || put == 0) return false;
        p += put;
        n -= put;
    }
    return true;
}

void put_u32(uint8_t* d, uint32_t v) { std::memcpy(d, &v, 4); }
void put_u64(uint8_t* d, uint64_t v) { std::memcpy(d, &v, 8); }

bool send_frame(uint8_t type, uint64_t recording, const std::string& payload) {
    uint8_t h[20] = {};
    put_u32(h, static_cast<uint32_t>(payload.size()));
    h[4] = type;
    h[5] = kVersion;
    put_u32(h + 8, g_generation);
    put_u64(h + 12, recording);
    return write_all(h, sizeof h) && (payload.empty() || write_all(payload.data(), payload.size()));
}

// ---- JSON（出力は組み立て、入力は平坦なオブジェクトだけ読む）----

std::string json_escape(const std::string& s) {
    std::string o;
    for (unsigned char c : s) {
        switch (c) {
            case '"': o += "\\\""; break;
            case '\\': o += "\\\\"; break;
            case '\n': o += "\\n"; break;
            case '\r': o += "\\r"; break;
            case '\t': o += "\\t"; break;
            default:
                if (c < 0x20) { char b[8]; std::snprintf(b, sizeof b, "\\u%04x", c); o += b; }
                else o += static_cast<char>(c);
        }
    }
    return o;
}

struct Json {
    std::map<std::string, std::string> v;  // 値は文字列ならデコード済み、それ以外は生のトークン
    std::string str(const char* k, const std::string& d = "") const { auto i = v.find(k); return i == v.end() ? d : i->second; }
    int64_t num(const char* k, int64_t d = 0) const { auto i = v.find(k); return i == v.end() ? d : std::strtoll(i->second.c_str(), nullptr, 10); }
    bool boolean(const char* k, bool d = false) const { auto i = v.find(k); return i == v.end() ? d : i->second == "true"; }
};

bool parse_json(const std::string& s, Json& out) {
    size_t i = 0;
    auto ws = [&] { while (i < s.size() && (s[i] == ' ' || s[i] == '\n' || s[i] == '\r' || s[i] == '\t')) ++i; };
    auto read_str = [&](std::string& r) -> bool {
        if (i >= s.size() || s[i] != '"') return false;
        ++i;
        while (i < s.size() && s[i] != '"') {
            if (s[i] == '\\' && i + 1 < s.size()) {
                ++i;
                switch (s[i]) {
                    case 'n': r += '\n'; break;
                    case 'r': r += '\r'; break;
                    case 't': r += '\t'; break;
                    case 'u': {
                        if (i + 4 >= s.size()) return false;
                        unsigned cp = static_cast<unsigned>(std::strtoul(s.substr(i + 1, 4).c_str(), nullptr, 16));
                        i += 4;
                        if (cp < 0x80) r += static_cast<char>(cp);
                        else if (cp < 0x800) { r += static_cast<char>(0xC0 | (cp >> 6)); r += static_cast<char>(0x80 | (cp & 0x3F)); }
                        else { r += static_cast<char>(0xE0 | (cp >> 12)); r += static_cast<char>(0x80 | ((cp >> 6) & 0x3F)); r += static_cast<char>(0x80 | (cp & 0x3F)); }
                        break;
                    }
                    default: r += s[i];
                }
            } else r += s[i];
            ++i;
        }
        if (i >= s.size()) return false;
        ++i;
        return true;
    };
    ws();
    if (i >= s.size() || s[i] != '{') return false;
    ++i;
    ws();
    if (i < s.size() && s[i] == '}') return true;
    while (i < s.size()) {
        ws();
        std::string key;
        if (!read_str(key)) return false;
        ws();
        if (i >= s.size() || s[i] != ':') return false;
        ++i;
        ws();
        std::string val;
        if (i < s.size() && s[i] == '"') { if (!read_str(val)) return false; }
        else { while (i < s.size() && s[i] != ',' && s[i] != '}' && s[i] != ' ') val += s[i++]; }
        out.v[key] = val;
        ws();
        if (i < s.size() && s[i] == ',') { ++i; continue; }
        if (i < s.size() && s[i] == '}') return true;
        return false;
    }
    return false;
}

std::string num(const char* k, int64_t v) { return std::string("\"") + k + "\":" + std::to_string(v); }

// ---- ネイティブ ----

struct Config {
    std::string model, language = "ja-JP";
    int rightContext = 3;
    bool endpointing = false;
    int stopHistoryMs = 800;
    int warmupMs = 4000;
};

struct StreamState {
    nemo_speech_asr_stream* stream = nullptr;
    uint64_t recording = 0;
    uint64_t pushed = 0;        // 受け入れ済みサンプル
    int64_t forceMs = 0;        // 0 = 強制終端なし
    int64_t utterance = 1;
    uint64_t unfinalStart = 0;  // 現在の発話の初回非空 partial のデコード済み位置（0 = 未確定）
    bool hasStart = false;
    bool forceRequested = false;
    std::string lastPartial;
    int64_t finals = 0;
};

nemo_speech_asr_recognizer* g_rec = nullptr;
Config g_cfg;

nemo_speech_asr_recognition_options make_options() {
    auto o = nemo_speech_asr_recognition_options_default();
    o.language_code = g_cfg.language.c_str();
    o.interim_results = true;
    o.stop_history_eou_ms = g_cfg.stopHistoryMs;
    return o;
}

bool send_error(uint64_t rec, const std::string& code, const std::string& msg, bool fatal) {
    return send_frame(Error, rec, "{\"code\":\"" + json_escape(code) + "\",\"message\":\"" + json_escape(msg) + "\",\"fatal\":" + (fatal ? "true" : "false") + "}");
}

std::string native_error() {
    const char* e = nemo_speech_asr_last_error();
    return e ? e : "unknown";
}

struct StepStats {
    int64_t results = 0;
};

// 1 件の結果を送る。partial は前回と同じ本文なら送らない。
bool emit_result(StreamState& st, nemo_speech_asr_result* r, StepStats& stats) {
    ++stats.results;
    const bool final_ = nemo_speech_asr_result_is_final(r);
    const char* t = nemo_speech_asr_result_alternative_count(r) > 0 ? nemo_speech_asr_result_transcript(r, 0) : "";
    std::string text = t ? t : "";
    const uint64_t processed = static_cast<uint64_t>(std::llround(static_cast<double>(nemo_speech_asr_result_audio_processed(r)) * kSampleRate));
    bool ok = true;
    if (final_) {
        ok = send_frame(Final, st.recording, "{" + num("utterance", st.utterance) + "," + num("processed", static_cast<int64_t>(processed)) +
                                                 ",\"forced\":" + (st.forceRequested ? "true" : "false") + ",\"text\":\"" + json_escape(text) + "\"}");
        ++st.utterance;
        ++st.finals;
        st.hasStart = false;
        st.forceRequested = false;
        st.lastPartial.clear();
    } else if (text != st.lastPartial) {
        if (!text.empty() && !st.hasStart) { st.hasStart = true; st.unfinalStart = processed; }
        st.lastPartial = text;
        ok = send_frame(Partial, st.recording, "{" + num("utterance", st.utterance) + "," + num("processed", static_cast<int64_t>(processed)) +
                                                   ",\"text\":\"" + json_escape(text) + "\"}");
    }
    if (!final_ && st.forceMs > 0 && st.hasStart && !st.forceRequested &&
        static_cast<int64_t>(processed - st.unfinalStart) >= st.forceMs * kSampleRate / 1000) {
        st.forceRequested = true;
        nemo_speech_asr_stream_force_endpoint(st.stream);
    }
    nemo_speech_asr_result_destroy(r);
    return ok;
}

// 取り出せるだけ取り出す。無限ループ防止に上限を置く。
bool drain(StreamState& st, StepStats& stats, bool& native_ok, std::string& err) {
    native_ok = true;
    for (int i = 0; i < 1024; ++i) {
        nemo_speech_asr_result* r = nullptr;
        if (nemo_speech_asr_stream_next(st.stream, &r) != NEMO_SPEECH_ASR_OK) { native_ok = false; err = native_error(); return true; }
        if (!r) return true;
        if (!emit_result(st, r, stats)) return false;
    }
    return true;
}

// 無音の別ストリームを最後まで推論して本番経路を暖める。
bool warmup(int64_t& first_step_us, int64_t& total_us, std::string& err) {
    auto opts = make_options();
    StreamState st;
    st.recording = 0;
    if (nemo_speech_asr_streaming_recognize(g_rec, &opts, &st.stream) != NEMO_SPEECH_ASR_OK) { err = native_error(); return false; }
    std::vector<float> silence(kMaxAudioSamples, 0.0f);
    const int64_t chunks = std::max<int64_t>(1, static_cast<int64_t>(g_cfg.warmupMs) * kSampleRate / 1000 / static_cast<int64_t>(kMaxAudioSamples));
    const auto t0 = Clock::now();
    first_step_us = 0;
    for (int64_t c = 0; c < chunks; ++c) {
        const auto s = Clock::now();
        if (nemo_speech_asr_stream_push_f32(st.stream, silence.data(), silence.size(), 0) != NEMO_SPEECH_ASR_OK) { err = native_error(); nemo_speech_asr_stream_close(st.stream); return false; }
        for (int i = 0; i < 1024; ++i) {
            nemo_speech_asr_result* r = nullptr;
            if (nemo_speech_asr_stream_next(st.stream, &r) != NEMO_SPEECH_ASR_OK) { err = native_error(); nemo_speech_asr_stream_close(st.stream); return false; }
            if (!r) break;
            nemo_speech_asr_result_destroy(r);
        }
        if (c == 0) first_step_us = us_since(s);
    }
    nemo_speech_asr_stream_finish(st.stream);
    for (int i = 0; i < 1024; ++i) {
        nemo_speech_asr_result* r = nullptr;
        if (nemo_speech_asr_stream_next(st.stream, &r) != NEMO_SPEECH_ASR_OK || !r) break;
        nemo_speech_asr_result_destroy(r);
    }
    nemo_speech_asr_stream_close(st.stream);
    total_us = us_since(t0);
    return true;
}

bool handle_init(const Json& j) {
    if (g_rec) return send_error(0, "bad_state", "init は 1 回だけ", true), false;
    g_cfg.model = j.str("modelPath");
    g_cfg.language = j.str("language", "ja-JP");
    g_cfg.rightContext = static_cast<int>(j.num("rightContext", 3));
    g_cfg.endpointing = j.boolean("endpointing", false);
    g_cfg.stopHistoryMs = static_cast<int>(j.num("stopHistoryMs", 800));
    g_cfg.warmupMs = static_cast<int>(j.num("warmupMs", 4000));
    if (g_cfg.model.empty()) return send_error(0, "bad_init", "modelPath が空", true), false;
    if (g_cfg.warmupMs < 0 || g_cfg.warmupMs > 60000) return send_error(0, "bad_init", "warmupMs が範囲外", true), false;

    const auto t0 = Clock::now();
    nemo_speech_asr_backend_config backend{sizeof backend, -1};
    nemo_speech_asr_model_config model{sizeof model, g_cfg.model.c_str(), nullptr};
    nemo_speech_asr_streaming_config streaming{};
    streaming.size = sizeof streaming;
    // CTC のバッファ窓（RNNT のこのモデルでは使われないが 0 は拒否される）。上流の既定値。
    streaming.chunk_size = 0.16f;
    streaming.ctc_left_padding = 1.92f;
    streaming.ctc_right_padding = 1.92f;
    streaming.rnnt_right_context = g_cfg.rightContext;
    nemo_speech_asr_endpointing_config ep{sizeof ep, g_cfg.endpointing, false, g_cfg.stopHistoryMs};
    nemo_speech_asr_recognizer_config cfg{};
    cfg.size = sizeof cfg;
    cfg.backend = &backend;
    cfg.model = &model;
    cfg.streaming = &streaming;
    cfg.endpointing = &ep;
    if (nemo_speech_asr_create(&cfg, &g_rec) != NEMO_SPEECH_ASR_OK) return send_error(0, "load_failed", native_error(), true), false;
    const int64_t load_us = us_since(t0);

    int64_t first_us = 0, warm_us = 0;
    if (g_cfg.warmupMs > 0) {
        std::string err;
        if (!warmup(first_us, warm_us, err)) return send_error(0, "warmup_failed", err, true), false;
    }
    send_frame(Ready, 0, "{" + num("loadMs", load_us / 1000) + "," + num("warmupMs", warm_us / 1000) + "," + num("warmupFirstStepMs", first_us / 1000) + "," +
                             num("totalMs", us_since(t0) / 1000) + ",\"nemo\":\"" + json_escape(nemo_speech_asr_version() ? nemo_speech_asr_version() : "") + "\"}");
    return true;
}

}  // namespace

int main() {
    // stdout をフレーム専用にする。C ランタイムの stdout は stderr へ向ける。
    g_in = GetStdHandle(STD_INPUT_HANDLE);
    HANDLE real_out = GetStdHandle(STD_OUTPUT_HANDLE);
    DuplicateHandle(GetCurrentProcess(), real_out, GetCurrentProcess(), &g_out, 0, FALSE, DUPLICATE_SAME_ACCESS);
    SetStdHandle(STD_OUTPUT_HANDLE, GetStdHandle(STD_ERROR_HANDLE));
    _dup2(2, 1);
    if (g_out == INVALID_HANDLE_VALUE || g_in == INVALID_HANDLE_VALUE) return 1;

    StreamState st;
    bool have_stream = false;
    std::vector<uint8_t> payload;
    bool hello_done = false;
    int64_t total_audio_us = 0;
    (void)total_audio_us;

    auto close_stream = [&] {
        if (have_stream) { nemo_speech_asr_stream_close(st.stream); st.stream = nullptr; have_stream = false; }
    };

    for (;;) {
        uint8_t h[20];
        if (!read_exact(h, sizeof h)) break;  // EOF: 親が閉じた
        uint32_t len;
        std::memcpy(&len, h, 4);
        const uint8_t type = h[4], ver = h[5];
        uint32_t gen;
        uint64_t rec;
        std::memcpy(&gen, h + 8, 4);
        std::memcpy(&rec, h + 12, 8);
        if (len > kMaxPayload || ver != kVersion) { send_error(rec, "bad_frame", "フレームが不正", true); break; }
        payload.resize(len);
        if (len > 0 && !read_exact(payload.data(), len)) break;
        if (!hello_done && type != Hello) { send_error(rec, "bad_state", "hello が先", true); break; }
        if (type == Hello) {
            g_generation = gen;
            hello_done = true;
            Json j;
            parse_json(std::string(payload.begin(), payload.end()), j);
            if (j.num("protocol", 0) != kVersion) { send_error(0, "protocol", "プロトコル版が違う", true); break; }
            send_frame(Hello, 0, "{\"protocol\":1,\"worker\":\"nemo-speech-worker\"}");
            continue;
        }
        if (gen != g_generation) { send_error(rec, "stale_generation", "世代が違う", true); break; }

        if (type == Init) {
            Json j;
            if (!parse_json(std::string(payload.begin(), payload.end()), j)) { send_error(0, "bad_init", "JSON が不正", true); break; }
            if (!handle_init(j)) break;
        } else if (type == Begin) {
            Json j;
            parse_json(std::string(payload.begin(), payload.end()), j);
            if (!g_rec) { send_error(rec, "bad_state", "ready 前の begin", true); break; }
            if (have_stream) { send_error(rec, "bad_state", "録音中の begin", true); break; }
            auto opts = make_options();
            if (j.num("stopHistoryMs", 0) > 0) opts.stop_history_eou_ms = static_cast<int32_t>(j.num("stopHistoryMs"));
            const auto t0 = Clock::now();
            st = StreamState{};
            st.recording = rec;
            st.forceMs = j.num("forceEndpointMs", 0);
            if (nemo_speech_asr_streaming_recognize(g_rec, &opts, &st.stream) != NEMO_SPEECH_ASR_OK) { send_error(rec, "begin_failed", native_error(), true); break; }
            have_stream = true;
            send_frame(Begun, rec, "{" + num("createUs", us_since(t0)) + "}");
        } else if (type == Audio) {
            if (!have_stream || rec != st.recording) { send_error(rec, "stale_recording", "録音 ID が違う", false); continue; }
            if (len < 8 || (len - 8) % 4 != 0) { send_error(rec, "bad_audio", "音声長が不正", true); break; }
            uint64_t start;
            std::memcpy(&start, payload.data(), 8);
            const size_t n = (len - 8) / 4;
            if (n == 0 || n > kMaxAudioSamples || start != st.pushed) { send_error(rec, "bad_audio", "開始位置または長さが不正", true); break; }
            std::vector<float> pcm(n);
            std::memcpy(pcm.data(), payload.data() + 8, n * 4);
            const auto t0 = Clock::now();
            if (nemo_speech_asr_stream_push_f32(st.stream, pcm.data(), n, 0) != NEMO_SPEECH_ASR_OK) { send_error(rec, "push_failed", native_error(), true); break; }
            st.pushed += n;
            StepStats stats;
            bool nok;
            std::string err;
            if (!drain(st, stats, nok, err)) break;
            if (!nok) { send_error(rec, "step_failed", err, true); break; }
            if (!send_frame(Ack, rec, "{" + num("endSample", static_cast<int64_t>(st.pushed)) + "," + num("stepUs", us_since(t0)) + "," + num("results", stats.results) + "}")) break;
        } else if (type == Finish) {
            if (!have_stream || rec != st.recording) { send_error(rec, "stale_recording", "録音 ID が違う", false); continue; }
            if (nemo_speech_asr_stream_finish(st.stream) != NEMO_SPEECH_ASR_OK) { send_error(rec, "finish_failed", native_error(), true); break; }
            StepStats stats;
            bool nok;
            std::string err;
            if (!drain(st, stats, nok, err)) break;
            if (!nok) { send_error(rec, "finish_failed", err, true); break; }
            const int64_t samples = static_cast<int64_t>(st.pushed), finals = st.finals;
            close_stream();
            send_frame(Ended, rec, "{" + num("samples", samples) + "," + num("utterances", finals) + ",\"aborted\":false}");
        } else if (type == Abort) {
            if (!have_stream || rec != st.recording) { send_frame(Ended, rec, "{\"samples\":0,\"utterances\":0,\"aborted\":true}"); continue; }
            const int64_t samples = static_cast<int64_t>(st.pushed), finals = st.finals;
            close_stream();
            send_frame(Ended, rec, "{" + num("samples", samples) + "," + num("utterances", finals) + ",\"aborted\":true}");
        } else {
            send_error(rec, "bad_type", "想定外の型", true);
            break;
        }
    }
    close_stream();
    if (g_rec) nemo_speech_asr_destroy(g_rec);
    return 0;
}
