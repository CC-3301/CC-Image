// 引擎核心（工单 27 自 main.cpp 抽离，随 iu_engine.dll 分发）
// 全部逻辑与输出点不变；输出经 log_out/log_err 回调（字节流与原 CLI 一致）。
// 命令面、命名规则、格式/质量控制为本项目原创；
// tiled 推理内核适配自 nihui/waifu2x-ncnn-vulkan、realcugan-ncnn-vulkan、
// Real-ESRGAN-ncnn-vulkan（均 MIT，见 NOTICE.md）
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <map>
#include <string>
#include <vector>
#include <algorithm>
#include <atomic>
#include <climits>
#include <clocale>
#include <cwctype>
#include <exception>
#include <filesystem>

#if _WIN32
#include <windows.h>
#include <shlwapi.h> // StrCmpLogicalW：序列化重命名的排序口径（与资源管理器一致）
#endif

// stb 为头文件库，实现必须在唯一包含点展开
#define STB_IMAGE_IMPLEMENTATION
#define STB_IMAGE_WRITE_IMPLEMENTATION
#define STB_IMAGE_RESIZE_IMPLEMENTATION
#include "stb_image.h"
#include "stb_image_write.h"
#include "stb_image_resize2.h"
#include "webp_image.h"
#include "jpeg_image.h"

// ncnn
#include "cpu.h"
#include "gpu.h"
#include "platform.h"

#include "waifu2x.h"
#include "realcugan.h"
#include "realesrgan.h"

#include "filesystem_utils.h"
#include "iu_log.h" // 引擎内部统一日志出口（模型实现与引擎核心共用，禁止直写 stderr）

#include "engine_api.h"
#include <cstdarg>

// ---- 输出 shim（工单 27）：全部输出点经调用方回调；行内容含结尾换行，UTF-8 ----
static iu_line_cb g_out_cb;
static iu_line_cb g_err_cb;
static void* g_user;

// 结构化事件回调（iu_run_events / iu_plan_run 传入）；非空即事件模式：由事件承载的结果行不再走行回调
static iu_event_cb g_event_cb;

// 取消处理：协作式取消标志。任意线程可置位（iu_request_cancel），iu_run 入口复位
static std::atomic<bool> g_cancel_requested(false);

static bool cancel_requested()
{
    return g_cancel_requested.load(std::memory_order_relaxed);
}

static void vlog(iu_line_cb cb, const char* fmt, va_list ap)
{
    if (!cb)
        return;
    va_list ap2;
    va_copy(ap2, ap);
    const int n = vsnprintf(NULL, 0, fmt, ap2);
    va_end(ap2);
    if (n <= 0)
        return;
    std::string s((size_t)n, '\0');
    vsnprintf(&s[0], (size_t)n + 1, fmt, ap);
    cb(s.c_str(), g_user);
}

static void log_out(const char* fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    vlog(g_out_cb, fmt, ap);
    va_end(ap);
}

static void log_err(const char* fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    vlog(g_err_cb, fmt, ap);
    va_end(ap);
}

static void print_usage()
{
    log_out("Usage: image-upscale -i input-path [options]...\n\n");
    log_out("  -i input-path        input image (jpg/jpeg/png/webp) or directory\n");
    log_out("  -m model-id          model id from models/manifest.conf, or 'none' for interpolation-only resize (default: waifu2x_upconv_7_art)\n");
    log_out("  -s scale             ratio mode: native scale of the model (default: 2.0)\n");
    log_out("  --width N            target-size mode: target width (exclusive with -s/--height)\n");
    log_out("  --height N           target-size mode: target height (exclusive with -s/--width)\n");
    log_out("  --denoise level      none/low/mid/high (default: none; model must support it)\n");
    log_out("  --down-filter f      resize filter when shrinking (and all resizing in -m none mode): lanczos/catmullrom/bicubic/box\n");
    log_out("                       (default: lanczos; only for shrinking — upscaling uses model passes)\n");
    log_out("  -f format            output image format jpg/png/webp/same (default: jpg; same = follow each input)\n");
    log_out("  -q quality           output quality 0-100 for jpg/webp (default: 90)\n");
    log_out("  -t tile-size         tile size (>=32/0=auto, default: 0)\n");
    log_out("  -g gpu-id            gpu device (-1=cpu, default: auto)\n");
    log_out("  --models-dir path    models directory (default: models)\n");
    log_out("  --suffix mode        where the -(model)-nN-<scale> segment goes: both (default) /\n");
    log_out("                       folder / file / none (folder = only the output folder name,\n");
    log_out("                       file = only the product file name, none = no segment)\n");
    log_out("  --no-rename          same as --suffix none: name the output after the input file\n");
    log_out("  --delete-input       delete the input file after its output is written to a temp file,\n");
    log_out("                       before the rename (skipped when the output overwrites the input)\n");
    log_out("  --sequence           name the products 001, 002, ... in each folder's natural order\n");
    log_out("                       (3-digit padding, more digits past 999; source names never change)\n");
    log_out("  --convert-only       convert only: decode and re-encode to -f format without upscaling\n");
    log_out("                       (no model/size/denoise needed; suffix segment is fixed to -conv)\n");
    log_out("  --subsampling c      JPG chroma subsampling for --convert-only: 420 (default)/422/444\n");
    log_out("  --png-alpha mode     PNG alpha for --convert-only: keep (default)/white\n");
    log_out("  --webp-lossless      WebP lossless encoding for --convert-only (ignores -q)\n");
    log_out("  --on-exist mode      what to do when the output path already exists: replace\n");
    log_out("                       (default) / skip / rename (append _1, _2, ...)\n");
    log_out("  -v                   verbose output\n");
    log_out("  -h                   show this help\n");
}

// 退出码：0 成功 / 1 参数错误 / 2 模型或推理失败 / 3 IO 错误 / 4 已取消
enum ExitCode
{
    EXIT_OK = 0,
    EXIT_PARAM = 1,
    EXIT_INFER = 2,
    EXIT_IO = 3,
    EXIT_CANCELLED = 4
};

// ---- 模型清单（引擎唯一解析点；GUI 经 iu_list_models 只读查询） ----
struct ModelInfo
{
    std::string id;
    std::string display;
    std::string group;
    std::string arch;  // waifu2x | cugan | rrdb | compact
    std::string dir;
    std::vector<int> scales;
    std::map<int, int> prepad; // scale → prepadding
    std::string in_blob;
    std::string out_blob;
    std::string tileauto; // upconv | cunet | cugan | realesrgan
    std::map<int, std::string> denoise; // 0=无 1=低 2=中 3=高 → 变体 token
    bool pro = false; // cugan 权重需 [0.15,0.85] 仿射归一化（工单 40）
};

static bool parse_manifest(const path_t& path, std::vector<ModelInfo>& out)
{
    FILE* fp = iu_fopen(path, "rb");
    if (!fp)
        return false;

    ModelInfo cur;
    bool any = false;
    char line[1024];
    auto flush = [&]() {
        if (any && !cur.id.empty())
        {
            out.push_back(cur);
            cur = ModelInfo();
            any = false;
        }
    };

    while (fgets(line, sizeof(line), fp))
    {
        std::string l = line;
        if (!l.empty() && (l[0] == '\xEF'))
            l = l.substr(3);
        while (!l.empty() && (l.back() == '\n' || l.back() == '\r' || l.back() == ' '))
            l.pop_back();
        if (l.empty() || l[0] == '#')
            continue;

        size_t sp = l.find(' ');
        if (sp == std::string::npos)
            continue;
        std::string key = l.substr(0, sp);
        std::string val = l.substr(sp + 1);

        if (key == "model")
        {
            flush();
            cur.id = val;
            any = true;
        }
        else if (key == "display") cur.display = val;
        else if (key == "group") cur.group = val;
        else if (key == "arch") cur.arch = val;
        else if (key == "dir") cur.dir = val;
        else if (key == "scale") cur.scales.push_back(atoi(val.c_str()));
        else if (key == "prepad")
        {
            size_t sp2 = val.find(' ');
            if (sp2 == std::string::npos)
            {
                for (int s : cur.scales)
                    cur.prepad[s] = atoi(val.c_str());
            }
            else
            {
                cur.prepad[atoi(val.substr(0, sp2).c_str())] = atoi(val.substr(sp2 + 1).c_str());
            }
        }
        else if (key == "in") cur.in_blob = val;
        else if (key == "out") cur.out_blob = val;
        else if (key == "tileauto") cur.tileauto = val;
        else if (key == "pro") cur.pro = (val == "yes");
        else if (key == "denoise")
        {
            size_t sp2 = val.find(' ');
            if (sp2 != std::string::npos)
            {
                std::string lvl = val.substr(0, sp2);
                int level = lvl == "none" ? 0 : lvl == "low" ? 1 : lvl == "mid" ? 2 : lvl == "high" ? 3 : -1;
                if (level >= 0)
                    cur.denoise[level] = val.substr(sp2 + 1);
            }
        }
    }
    fclose(fp);
    flush();
    return true;
}

// 定位并解析模型清单：显式 models_dir 优先；否则 exe 目录/models > exe 上级/models > CWD/models
static bool load_models(path_t explicit_dir, bool given, std::vector<ModelInfo>& models, path_t& models_dir)
{
    models_dir = explicit_dir;
    if (!given)
    {
        const path_t exe_dir = get_executable_directory();
        for (const path_t& cand : { exe_dir + PATHSTR("models"),
                                    exe_dir + PATHSTR("../models"),
                                    path_t(PATHSTR("models")) })
        {
            std::error_code ec;
            if (std::filesystem::exists(std::filesystem::u8path(iu_utf8_encode(cand + PATHSTR("/manifest.conf"))), ec))
            {
                models_dir = cand;
                break;
            }
        }
    }
    return parse_manifest(models_dir + PATHSTR("/manifest.conf"), models) && !models.empty();
}

static std::string json_escape(const std::string& s)
{
    std::string out;
    out.reserve(s.size());
    for (unsigned char c : s)
    {
        switch (c)
        {
        case '"': out += "\\\""; break;
        case '\\': out += "\\\\"; break;
        case '\n': out += "\\n"; break;
        case '\r': out += "\\r"; break;
        case '\t': out += "\\t"; break;
        default:
            if (c < 0x20)
            {
                char buf[8];
                snprintf(buf, sizeof(buf), "\\u%04x", c);
                out += buf;
            }
            else
                out.push_back((char)c);
            break;
        }
    }
    return out;
}

// ---- 结构化事件（事件模式下由事件承载结果行；kind、字段与错误码见 engine_api.h） ----
static bool event_mode()
{
    return g_event_cb != 0;
}

static void emit_event_json(const std::string& json)
{
    if (!g_event_cb)
        return;
    std::string line = json;
    line += '\n';
    g_event_cb(line.c_str(), g_user);
}

static void emit_progress_event(int done, int total)
{
    emit_event_json("{\"kind\":\"progress\",\"done\":" + std::to_string(done) +
                    ",\"total\":" + std::to_string(total) + "}");
}

// 逐文件结果：kind 为 file_done 或 file_skipped
static void emit_file_event(const char* kind, const path_t& input, const path_t& output)
{
    emit_event_json(std::string("{\"kind\":\"") + kind + "\",\"input\":\"" +
                    json_escape(iu_to_utf8(input)) + "\",\"output\":\"" +
                    json_escape(iu_to_utf8(output)) + "\"}");
}

// 单文件失败：path 为该失败对应的输入或产物路径，message 为命令行会输出的原始错误文本
static void emit_file_failed_event(const char* code, const path_t& path, const std::string& message)
{
    emit_event_json(std::string("{\"kind\":\"file_failed\",\"code\":\"") + code + "\",\"path\":\"" +
                    json_escape(iu_to_utf8(path)) + "\",\"message\":\"" + json_escape(message) + "\"}");
}

static void emit_task_done_event()
{
    emit_event_json("{\"kind\":\"task_done\"}");
}

static void emit_error_event(const char* code, int exit_code)
{
    emit_event_json(std::string("{\"kind\":\"error\",\"code\":\"") + (code ? code : "") +
                    "\",\"exit_code\":" + std::to_string(exit_code) + "}");
}

// 可用降噪档位（升序，0=无 1=低 2=中 3=高）：只列清单声明且引擎校验接受的档位
static std::vector<int> denoise_levels(const ModelInfo& mi)
{
    std::vector<int> levels;
    for (int lvl = 0; lvl <= 3; ++lvl)
    {
        if (mi.denoise.count(lvl))
            levels.push_back(lvl);
    }
    return levels;
}

// AUTO 资格：无/低/中/高 四档齐备
static bool denoise_auto_eligible(const ModelInfo& mi)
{
    return mi.denoise.count(0) && mi.denoise.count(1) &&
           mi.denoise.count(2) && mi.denoise.count(3);
}

// 一个模型一行 JSON（含结尾 '\n'），只输出 GUI 所需字段；键名与 GUI 的 ModelEntry 字段同名
static void emit_model_json(const ModelInfo& mi, iu_line_cb cb, void* user)
{
    if (!cb)
        return;
    std::string s = "{\"id\":\"";
    s += json_escape(mi.id);
    s += "\",\"display\":\""; s += json_escape(mi.display);
    s += "\",\"group\":\""; s += json_escape(mi.group);
    s += "\",\"arch\":\""; s += json_escape(mi.arch);
    s += "\",\"dir\":\""; s += json_escape(mi.dir);
    s += "\",\"scales\":[";
    for (size_t i = 0; i < mi.scales.size(); ++i)
    {
        if (i)
            s += ",";
        s += std::to_string(mi.scales[i]);
    }
    s += "],\"prepad\":{";
    bool first = true;
    for (const auto& kv : mi.prepad)
    {
        if (!first)
            s += ",";
        first = false;
        s += "\"" + std::to_string(kv.first) + "\":" + std::to_string(kv.second);
    }
    s += "},\"inBlob\":\""; s += json_escape(mi.in_blob);
    s += "\",\"outBlob\":\""; s += json_escape(mi.out_blob);
    s += "\",\"tileauto\":\""; s += json_escape(mi.tileauto);
    s += "\",\"denoise\":{";
    first = true;
    for (const auto& kv : mi.denoise)
    {
        if (!first)
            s += ",";
        first = false;
        s += "\"" + std::to_string(kv.first) + "\":\"" + json_escape(kv.second) + "\"";
    }
    s += "},\"denoiseLevels\":[";
    const std::vector<int> levels = denoise_levels(mi);
    for (size_t i = 0; i < levels.size(); ++i)
    {
        if (i)
            s += ",";
        s += std::to_string(levels[i]);
    }
    s += "],\"denoiseAuto\":";
    s += denoise_auto_eligible(mi) ? "true" : "false";
    s += "}\n";
    cb(s.c_str(), user);
}

// ---- 引擎多态包装：尺寸模式需要按文件倍数重载模型 ----
struct IEngine
{
    virtual int load_files(const std::wstring& parampath, const std::wstring& binpath) = 0;
    virtual int process(const ncnn::Mat& inimage, ncnn::Mat& outimage) const = 0;
    virtual iu::BackendConfig& config() = 0;
    // 配置字段由骨架的 BackendConfig 承载
    void configure(int scale, int denoise_level, int tilesize, int prepadding)
    {
        iu::BackendConfig& c = config();
        c.noise = denoise_level;
        c.scale = scale;
        c.tilesize = tilesize;
        c.prepadding = prepadding;
    }
    virtual ~IEngine() = default;
};

struct Waifu2xEngine : IEngine
{
    Waifu2x impl;
    Waifu2xEngine(int gpuid, int num_threads) : impl(gpuid, false, num_threads) {}
    int load_files(const std::wstring& p, const std::wstring& b) override { return impl.load(p, b); }
    int process(const ncnn::Mat& in, ncnn::Mat& out) const override { return impl.process(in, out); }
    iu::BackendConfig& config() override { return impl.cfg; }
};

struct CuganEngine : IEngine
{
    RealCUGAN impl;
    CuganEngine(int gpuid, int num_threads, bool pro) : impl(gpuid, false, num_threads)
    {
        impl.cfg.pro = pro;
        // 同步档位固定 2（rough sync）：档位 3（very rough）的缓存网格与 stage2 不一致
        // （very_rough 按 32px 网格写键、stage2 按 tilesize 读键，且尾部图块无人写入），
        // 启用后会静默出坏图。勿改回 3。
        impl.cfg.syncgap = 2;
    }
    int load_files(const std::wstring& p, const std::wstring& b) override { return impl.load(p, b); }
    int process(const ncnn::Mat& in, ncnn::Mat& out) const override { return impl.process(in, out); }
    iu::BackendConfig& config() override { return impl.cfg; }
};

struct RealesrganEngine : IEngine
{
    RealESRGAN impl;
    RealesrganEngine(int gpuid, int num_threads) : impl(gpuid, num_threads, false) {}
    int load_files(const std::wstring& p, const std::wstring& b) override { return impl.load(p, b); }
    int process(const ncnn::Mat& in, ncnn::Mat& out) const override { return impl.process(in, out); }
    iu::BackendConfig& config() override { return impl.cfg; }
};
// stb 写文件回调：聚合到内存缓冲
struct MemBuffer
{
    std::vector<unsigned char> data;
};

static void stb_write_callback(void* context, void* data, int size)
{
    MemBuffer* buf = (MemBuffer*)context;
    const unsigned char* p = (const unsigned char*)data;
    buf->data.insert(buf->data.end(), p, p + size);
}

static bool write_file_wide(const std::wstring& path, const unsigned char* data, size_t len)
{
    FILE* fp = iu_fopen(path, "wb");
    if (!fp)
        return false;
    size_t written = fwrite(data, 1, len, fp);
    fclose(fp);
    return written == len;
}

// alpha 拍平到白底：RGBA -> RGB（alpha 全流程在工单 04 实现）
static unsigned char* flatten_alpha_to_white(unsigned char* pixeldata, int w, int h)
{
    unsigned char* rgb = (unsigned char*)malloc((size_t)w * h * 3);
    if (!rgb)
        return NULL;
    for (int i = 0; i < w * h; i++)
    {
        const unsigned char* px = pixeldata + (size_t)i * 4;
        unsigned char* out = rgb + (size_t)i * 3;
        for (int ch = 0; ch < 3; ch++)
        {
            int a = px[3];
            out[ch] = (unsigned char)((px[ch] * a + 255 * (255 - a) + 127) / 255);
        }
    }
    return rgb;
}

// 灰度（可能带 alpha）→ RGB
static unsigned char* gray_to_rgb(unsigned char* pixeldata, int w, int h, int c)
{
    unsigned char* rgb = (unsigned char*)malloc((size_t)w * h * 3);
    if (!rgb)
        return NULL;
    for (int p = 0; p < w * h; p++)
    {
        const unsigned char* px = pixeldata + (size_t)p * c;
        unsigned char* out = rgb + (size_t)p * 3;
        int a = c == 2 ? px[1] : 255;
        for (int ch = 0; ch < 3; ch++)
            out[ch] = (unsigned char)((px[0] * a + 255 * (255 - a) + 127) / 255);
    }
    return rgb;
}

// 灰度 + alpha → RGBA（保留透明通道）
static unsigned char* gray_to_rgba(unsigned char* pixeldata, int w, int h)
{
    unsigned char* rgba = (unsigned char*)malloc((size_t)w * h * 4);
    if (!rgba)
        return NULL;
    for (int p = 0; p < w * h; p++)
    {
        const unsigned char* px = pixeldata + (size_t)p * 2;
        unsigned char* out = rgba + (size_t)p * 4;
        out[0] = out[1] = out[2] = px[0];
        out[3] = px[1];
    }
    return rgba;
}


// 伪影启发式估计（工单 06）：JPEG 块效应差分 → 规范降噪档位（0=无 1=低 2=中 3=高）
// 仅看亮度近似（R 通道）以保持确定性；降采样限速
static int estimate_denoise_level(const unsigned char* rgb, int w, int h)
{
    if (w < 9 || h < 2)
        return 0;

    const int step = std::max(1, w / 256);

    // 水平块效应：8 像素块边界差分 vs 块内差分
    double b_sum = 0, i_sum = 0;
    long b_n = 0, i_n = 0;
    for (int y = 0; y < h; y += step)
    {
        const unsigned char* row = rgb + (size_t)y * w * 3;
        for (int x = 1; x < w; x += step)
        {
            int d = abs(row[(size_t)x * 3] - row[(size_t)(x - 1) * 3]);
            if (x % 8 == 0) { b_sum += d; b_n++; }
            else { i_sum += d; i_n++; }
        }
    }
    double boundary = b_n ? b_sum / b_n : 0.0;
    double inner = i_n ? i_sum / i_n : 0.0;
    double blockiness = boundary - inner;
    if (blockiness < 0)
        blockiness = 0;

    // 垂直方向同判（JPEG 8x8 块两轴皆有）
    double bv_sum = 0, iv_sum = 0;
    long bv_n = 0, iv_n = 0;
    for (int y = 1; y < h; y += step)
    {
        const unsigned char* row = rgb + (size_t)y * w * 3;
        const unsigned char* prev = row - (size_t)w * 3;
        for (int x = 0; x < w; x += step)
        {
            int d = abs(row[(size_t)x * 3] - prev[(size_t)x * 3]);
            if (y % 8 == 0) { bv_sum += d; bv_n++; }
            else { iv_sum += d; iv_n++; }
        }
    }
    double vboundary = bv_n ? bv_sum / bv_n : 0.0;
    double vinner = iv_n ? iv_sum / iv_n : 0.0;
    double vblockiness = vboundary - vinner;
    if (vblockiness < 0)
        vblockiness = 0;

    const double score = (blockiness + vblockiness) / 2.0;
    if (score >= 6.0)
        return 3;
    if (score >= 2.5)
        return 2;
    if (score >= 0.8)
        return 1;
    return 0;
}

// 档位解析：AUTO 按像素伪影估计，否则用固定档位
static int resolve_denoise_level(bool denoise_auto, int fixed_level, const unsigned char* rgb, int w, int h)
{
    return denoise_auto ? estimate_denoise_level(rgb, w, h) : fixed_level;
}

// 首文件降噪探测（工单 39）：AUTO 的档位逐文件解析，而输出目录名必须在建目录前定下来，
// 只能体现首文件档位——故先解一次首文件。解码/内存失败返回 0（等同"无降噪"）。
static int probe_denoise_level(const path_t& path, const path_t& format)
{
    FILE* fp = iu_fopen(path, "rb");
    if (!fp)
        return 0;
    fseek(fp, 0, SEEK_END);
    long length = ftell(fp);
    rewind(fp);
    if (length <= 0)
    {
        fclose(fp);
        return 0;
    }
    unsigned char* filedata = (unsigned char*)malloc((size_t)length);
    if (!filedata)
    {
        fclose(fp);
        return 0;
    }
    size_t rd = fread(filedata, 1, length, fp);
    fclose(fp);
    if (rd != (size_t)length)
    {
        free(filedata);
        return 0;
    }

    unsigned char* pixeldata = 0;
    int w = 0, h = 0, c = 0;
    if (length > 12 && memcmp(filedata, "RIFF", 4) == 0 && memcmp(filedata + 8, "WEBP", 4) == 0)
        pixeldata = webp_load(filedata, (int)length, &w, &h, &c);
    if (!pixeldata)
        pixeldata = stbi_load_from_memory(filedata, (int)length, &w, &h, &c, 0);
    free(filedata);
    if (!pixeldata)
        return 0;

    // 与 run_files 的解码后处理保持一致：估计器只看 RGB 三通道
    unsigned char* rgb = pixeldata;
    if (c == 4 && format != PATHSTR("jpg"))
    {
        rgb = (unsigned char*)malloc((size_t)w * h * 3);
        if (rgb)
            for (int i = 0; i < w * h; i++)
                memcpy(rgb + (size_t)i * 3, pixeldata + (size_t)i * 4, 3);
    }
    else if (c == 4)
    {
        rgb = flatten_alpha_to_white(pixeldata, w, h);
    }
    else if (c == 1 || c == 2)
    {
        rgb = gray_to_rgb(pixeldata, w, h, c);
    }

    int level = 0;
    if (rgb)
    {
        level = resolve_denoise_level(true, 0, rgb, w, h);
        if (rgb != pixeldata)
            free(rgb);
    }
    free(pixeldata);
    return level;
}

// 模型目录规范化（确保尾部分隔符，便于拼接 manifest.conf）
static std::wstring mi_dir(const std::wstring& dir)
{
    if (!dir.empty() && dir.back() != L'/')
        return dir + L"/";
    return dir;
}

// ASCII → 宽字符（清单 id/变体 token 均为 ASCII，足够）
static std::wstring widen(const std::string& s)
{
    return std::wstring(s.begin(), s.end());
}

// ---- 降采样滤镜（工单 42）：只在“缩小”路径生效；放大一律由多轮模型完成（工单 43）----
// 名字沿用界面标签（三次卷积家族里 Bicubic/Mitchell/Catmull-Rom 常被混用，本项目里
// Bicubic = Mitchell-Netravali、Catmull-Rom = 插值型三次卷积）
enum ResizeFilter
{
    RF_LANCZOS3 = 0, // 界面 Lanczos：Lanczos-3，最锐，可能振铃
    RF_CATMULLROM,   // 界面 Catmull-Rom：较锐，轻微振铃
    RF_BICUBIC,      // 界面 Bicubic：Mitchell-Netravali，无振铃、较柔
    RF_BOX,          // 界面 Box：面积平均（stb 的梯形/盒核，整数倍时等同盒式）
};

static const wchar_t* const kDownFilterNames[] = { L"lanczos", L"catmullrom", L"bicubic", L"box" };
static const int kDownFilterCount = (int)(sizeof(kDownFilterNames) / sizeof(kDownFilterNames[0]));

// Lanczos-3 核：sinc(x) * sinc(x/3)。stb 传进来的 x 已是输出像素单位，
// 缩小时由其内部按 1/scale 放宽支持域（与内置核同约定），故支持域恒为 3。
static float lanczos3_kernel(float x, float scale, void* user_data)
{
    (void)scale; (void)user_data;
    if (x < 0.0f) x = -x;
    if (x < 1e-6f) return 1.0f;
    if (x >= 3.0f) return 0.0f;
    const float px = 3.14159265358979323846f * x;
    return (3.0f * sinf(px) * sinf(px / 3.0f)) / (px * px);
}

static float lanczos3_support(float scale, void* user_data)
{
    (void)scale; (void)user_data;
    return 3.0f;
}

// 高质量等比缩放（通道数 1/3/4；输出为 uchar 交错布局）
// down_filter：仅用于“缩小”（目标尺寸模式的收尾缩放、直通缩放）；
// 放大已由多轮模型完成（工单 43），这里的非缩小分支只是保底（如收尾尺寸因四舍五入
// 比模型输出多 1 像素），用 RF_BICUBIC（= Mitchell-Netravali，工单 42 的定名）。
static bool resize_rgb(const ncnn::Mat& src, ncnn::Mat& dst, int out_w, int out_h, int channels, int down_filter)
{
    stbir_pixel_layout layout = (stbir_pixel_layout)channels;
    dst.create(out_w, out_h, (size_t)channels, channels); // 与引擎 outimage 约定一致（编码器以 elempack 为通道数）

    const bool shrinking = out_w < src.w && out_h < src.h;
    const int filter = shrinking ? down_filter : RF_BICUBIC;

    if (filter == RF_LANCZOS3)
    {
        // stb 没有内置 Lanczos，走自定义核（高级 API）
        STBIR_RESIZE r;
        stbir_resize_init(&r, src.data, src.w, src.h, src.w * channels,
            dst.data, out_w, out_h, out_w * channels, layout, STBIR_TYPE_UINT8);
        if (!stbir_set_filter_callbacks(&r, lanczos3_kernel, lanczos3_support, lanczos3_kernel, lanczos3_support))
        {
            return false;
        }
        return stbir_resize_extended(&r) != 0;
    }

    stbir_filter builtin = STBIR_FILTER_CATMULLROM;
    switch (filter)
    {
    case RF_BICUBIC: builtin = STBIR_FILTER_MITCHELL; break;
    case RF_BOX:     builtin = STBIR_FILTER_BOX; break;
    default:         builtin = STBIR_FILTER_CATMULLROM; break; // RF_CATMULLROM
    }
    return stbir_resize((const unsigned char*)src.data, src.w, src.h, src.w * channels,
        (unsigned char*)dst.data, out_w, out_h, out_w * channels,
        layout, STBIR_TYPE_UINT8, STBIR_EDGE_CLAMP, builtin) != 0;
}

// 目标尺寸模式的原生档计划（工单 43）：放大一律由模型完成，不做插值放大
// 规则：在“轮数最少”的方案里取“累积倍率最小”的档位组合（每轮一个可用原生档）——
//   1) 存在单档 ≥ 目标倍率 → 就是那一档（与旧行为一致、收尾缩放最温和）；
//   2) 目标超过模型最大原生档 → 逐轮叠加（如 2x 模型要 3 倍 → 2x 再 2x = 4x，再缩小）。
// 计划保证累积尺寸 ≥ 目标，收尾 resize 永远是缩小。
static void plan_dfs(const std::vector<int>& scales, double ratio, int depth, int maxdepth,
                     double acc, std::vector<int>& cur, std::vector<int>& best, double& best_acc)
{
    if (acc >= ratio)
    {
        if (best.empty() || acc < best_acc || (acc == best_acc && cur.size() < best.size()))
        {
            best = cur;
            best_acc = acc;
        }
        return;
    }
    if (depth == maxdepth)
        return;
    for (int s : scales)
    {
        cur.push_back(s);
        plan_dfs(scales, ratio, depth + 1, maxdepth, acc * s, cur, best, best_acc);
        cur.pop_back();
    }
}

static std::vector<int> plan_native_scales(const ModelInfo& mi, double ratio)
{
    std::vector<int> best;
    if (mi.scales.empty())
        return best;

    std::vector<int> cur;
    double best_acc = 0.0;
    plan_dfs(mi.scales, ratio, 0, 12, 1.0, cur, best, best_acc);
    if (!best.empty())
        return best;

    // 兜底（比率大到 12 轮仍不达标，正常不会走到）：用最小原生档重复
    const int smin = mi.scales.front();
    double acc = 1.0;
    while (acc < ratio)
    {
        best.push_back(smin);
        acc *= smin;
    }
    return best;
}

// ---- 模型文件解析（按架构与倍数/降噪档） ----
static bool resolve_model_files(const std::wstring& models_dir, const ModelInfo& mi, int scale, int denoise_level,
                                path_t& parampath, path_t& binpath, int& prepadding)
{
    path_t model_dir = models_dir + PATHSTR("/") + widen(mi.dir);

    // 档位必须由清单声明：AUTO 按文件估计出的档位（如 1/2）在只有 无/高 的模型上并不存在，
    // 早期直接 .at() 会抛 std::out_of_range 且无人捕获 → std::terminate（拖垮宿主 GUI）。
    auto dit = mi.denoise.find(denoise_level);
    if (dit == mi.denoise.end())
        return false;
    const std::string& token = dit->second;

    if (mi.arch == "waifu2x")
    {
        char seg[32];
        snprintf(seg, sizeof(seg), "noise%s_scale2.0x_model", token.c_str());
        parampath = sanitize_filepath(model_dir + PATHSTR("/") + widen(seg) + PATHSTR(".param"));
        binpath = sanitize_filepath(model_dir + PATHSTR("/") + widen(seg) + PATHSTR(".bin"));
    }
    else if (mi.arch == "cugan")
    {
        char seg[64];
        snprintf(seg, sizeof(seg), "up%dx-%s", scale, token.c_str());
        parampath = sanitize_filepath(model_dir + PATHSTR("/") + widen(seg) + PATHSTR(".param"));
        binpath = sanitize_filepath(model_dir + PATHSTR("/") + widen(seg) + PATHSTR(".bin"));
    }
    else
    {
        parampath = sanitize_filepath(models_dir + PATHSTR("/") + widen(mi.dir + "/" + token + ".param"));
        binpath = sanitize_filepath(models_dir + PATHSTR("/") + widen(mi.dir + "/" + token + ".bin"));
    }
    prepadding = mi.prepad.count(scale) ? mi.prepad.at(scale) : 0;
    return true;
}

// 产物名的命名段：模型显示名、降噪段、倍率/尺寸段
// 跑前守卫与 run_files 共用同一份计划；构造一律具名赋值，不依赖字段顺序
// 输出扩展名是逐文件参数（--format same 时跟随每个输入自己的扩展名），不进命名段
struct NamingSegments
{
    std::wstring display;     // 模型显示名（产物名的 -(<display>) 段）
    std::wstring denoise_seg; // 降噪段（-nN；直通缩放不写）
    std::wstring scale_seg;   // 倍率/尺寸段（2.0x / 128x）
};

// 添加后缀四态：决定 -(模型名)-nN-<倍率|尺寸> 段落在输出文件夹名上还是产物文件名上
// （直通缩放的 -(Resize)-<尺寸> 段同一条规则）
enum SuffixMode
{
    SUFFIX_BOTH = 0,   // 开（两者，默认）：段在输出文件夹名上，产物文件名按 AUTO 逐文件档位补 -nN
    SUFFIX_FOLDER = 1, // 开（文件夹）：段只在输出文件夹名上，产物文件名永远干净
    SUFFIX_FILE = 2,   // 开（文件）：不建输出目录，段整段落在产物文件名上
    SUFFIX_NONE = 3    // 关：都不带
};

// 输出已存在时的处理（转换模式）：替换默认；跳过不处理该文件；重命名同目录取 名_1/名_2…
enum OnExistMode
{
    ON_EXIST_REPLACE = 0,
    ON_EXIST_SKIP = 1,
    ON_EXIST_RENAME = 2
};

// 是否建输出目录、把段挂在该目录名上（开（两者）/开（文件夹））
static bool suffix_uses_folder(SuffixMode mode)
{
    return mode == SUFFIX_BOTH || mode == SUFFIX_FOLDER;
}

// 段是否落在产物文件名上（开（两者）/开（文件））。单文件输入没有输出文件夹可挂段，按这一条判：
// 落文件名时写整段，开（文件夹）/关时产物 = 原文件名 + 输出格式扩展名
static bool suffix_puts_segment_in_name(SuffixMode mode)
{
    return mode == SUFFIX_BOTH || mode == SUFFIX_FILE;
}

// 运行期标量参数（工单 61）：构造一律具名赋值（工单 65），不依赖字段顺序
// 类内初值取「未设置」语义：quality=-1 / run_scale=0 / target_value=0 均在各自合法域之外，
// 漏填不会被当成有效值；tilesize=0 等于 CLI 的「自动」，down_filter 等于 CLI 默认的 Lanczos
struct RunOptions
{
    path_t format;                       // 输出编码容器（jpg/png/webp）；空串不是哨兵：无人校验，会落进 WebP 分支
    int quality = -1;                    // jpg/webp 质量（合法域 0-100）
    int run_scale = 0;                   // 倍率模式的原生倍数（合法域 ≥1）
    bool target_mode = false;            // 目标尺寸模式
    int target_value = 0;                // 目标宽或高（合法域 >0）
    bool target_is_width = true;         // target_value 是宽（与 CLI 默认一致）
    int down_filter = RF_LANCZOS3;       // 降采样滤镜（与 CLI 默认同源：RF_LANCZOS3）
    int tilesize = 0;                    // 0 = 按显存自动
    bool denoise_auto = false;
    bool verbose = false;
    SuffixMode suffix = SUFFIX_BOTH; // 四态：段落在输出文件夹名上还是产物文件名上
    bool delete_input = false; // 写成完整 tmp 后、改名成目标前删除（源与目标同路径时跳过）
    bool format_same = false;  // 工单 71：输出格式跟随每个输入自己的格式（扩展名保留输入拼写）
    bool sequence = false;     // 序列化重命名：产物名主干换成按自然序发的 001/002/…
    bool convert_only = false; // 只转换不超分：跳模型/尺寸/降噪，只做解码 → 目标格式重编码
    OnExistMode on_exist = ON_EXIST_REPLACE; // 产物路径已存在时：替换默认，跳过不处理，重命名加 _1/_2…
    bool no_model = false;     // 无模型仅插值缩放（-m none）：不加载模型，直接按目标插值缩放
    double scale_arg = 1.0;    // 倍率模式的目标倍率（无模型模式用于计算输出尺寸）
    int jpg_subsampling = 2;   // 转换模式 JPG 二次采样：0 = 4:4:4，1 = 4:2:2，2 = 4:2:0
    bool png_keep_alpha = true; // 转换模式 PNG 是否保留透明通道（关 = 铺白底）
    bool webp_lossless = false; // 转换模式 WebP 无损（开时忽略质量）
};

// 工单 69/68：路径比较的公共口径 —— 先 weakly_canonical，把「输入写 A.PNG、
// 产物写 A.png」这类写法差异归一到盘上真实大小写；再用 CompareStringOrdinal(..., TRUE) 做大小写
// 不敏感比较（不用 towlower：其结果依赖进程 locale）。规范化失败（不存在 / 非法路径）时退回原串
static std::wstring canonical_path_key(const path_t& p)
{
    std::error_code ec;
    const std::filesystem::path c = std::filesystem::weakly_canonical(iu_fs_path(p), ec);
    return ec ? p : iu_fs_path_w(c);
}

// 大小写不敏感的严格弱序（口径同上）—— 供「按路径建索引」的容器使用（工单 68 的产物撞输入检测），
// 不必先把路径折成小写串：折大小写要么依赖 locale、要么自写规则，都是多一个真相来源
#if !_WIN32
// 只折叠 ASCII：不依赖 locale，跨机器结果一致（Windows 侧用 CompareStringOrdinal 的不变语义）
static wchar_t ordinal_lower(wchar_t c)
{
    return (c >= L'A' && c <= L'Z') ? (wchar_t)(c - L'A' + L'a') : c;
}
#endif

struct OrdinalLess
{
    bool operator()(const std::wstring& a, const std::wstring& b) const
    {
#if _WIN32
        return CompareStringOrdinal(a.c_str(), (int)a.size(), b.c_str(), (int)b.size(), TRUE) == CSTR_LESS_THAN;
#else
        const size_t n = a.size() < b.size() ? a.size() : b.size();
        for (size_t i = 0; i < n; i++)
        {
            const wchar_t ca = ordinal_lower(a[i]);
            const wchar_t cb = ordinal_lower(b[i]);
            if (ca != cb)
                return ca < cb;
        }
        return a.size() < b.size();
#endif
    }
};

// 序列化重命名的排序口径：数字按大小、字母不分大小写；中文的拼音序来自 Windows 系统 collation
// （StrCmpLogicalW 是资源管理器自身用的比较器，中文按系统 locale 排），只在 Windows 上成立。
// 非 Windows 分支只有开发与测试用途，按「数字按值 → ASCII 字母忽略大小写 → 其余按序数」近似，
// 不做拼音：排序结果不承诺与 Windows 一致
static int compare_natural(const std::wstring& a, const std::wstring& b)
{
#if _WIN32
    return StrCmpLogicalW(a.c_str(), b.c_str());
#else
    size_t i = 0;
    size_t j = 0;
    while (i < a.size() && j < b.size())
    {
        const bool a_digit = a[i] >= L'0' && a[i] <= L'9';
        const bool b_digit = b[j] >= L'0' && b[j] <= L'9';
        if (a_digit && b_digit)
        {
            // 数字段按值比较：跳过前导零后先比位数（位数少的更小），位数相同再逐位比
            size_t ai = i;
            size_t bj = j;
            while (ai < a.size() && a[ai] == L'0')
                ai++;
            while (bj < b.size() && b[bj] == L'0')
                bj++;
            size_t ae = ai;
            size_t be = bj;
            while (ae < a.size() && a[ae] >= L'0' && a[ae] <= L'9')
                ae++;
            while (be < b.size() && b[be] >= L'0' && b[be] <= L'9')
                be++;
            const size_t alen = ae - ai;
            const size_t blen = be - bj;
            if (alen != blen)
                return alen < blen ? -1 : 1;
            for (size_t k = 0; k < alen; k++)
            {
                if (a[ai + k] != b[bj + k])
                    return a[ai + k] < b[bj + k] ? -1 : 1;
            }
            // 数值相等（如 1 与 01）→ 继续比后续字符
            i = ae;
            j = be;
            continue;
        }
        const wchar_t ca = ordinal_lower(a[i]);
        const wchar_t cb = ordinal_lower(b[j]);
        if (ca != cb)
            return ca < cb ? -1 : 1;
        i++;
        j++;
    }
    if (i < a.size())
        return 1;
    if (j < b.size())
        return -1;
    return 0;
#endif
}

// 工单 69：两张路径是否指向**同一个文件** —— 判据是「产物原地覆盖了输入」时不得删输入
// （删的就是刚写出的产物）
static bool path_equal_ci(const path_t& a, const path_t& b)
{
    const std::wstring ka = canonical_path_key(a);
    const std::wstring kb = canonical_path_key(b);
    const OrdinalLess less;
    return !less(ka, kb) && !less(kb, ka); // 等价 = 互不小于
}

// 目标路径已存在、且它与 p 的文件名只有拼写（大小写）不同时，返回盘上的真实目录项名；否则返回空串。
// 用途：rename 以源名为准落地，若目标已存在（原地覆盖源文件、覆盖上一轮产物），直接把 tmp 改名
// 成计算出的 outpath 会把目录项改写成 outpath 的拼写 —— NTFS 大小写不敏感，A.PNG 配 `-f png`
// 时 outpath 是 A.png，同一个文件的名字却会被改写成 A.png。weakly_canonical 会把已存在的部分解析回
// 真实大小写（与路径比较用同一口径，见 canonical_path_key）。
// 只认「同一名字、仅拼写不同」：名字实质不同时（如目标是指向别处的符号链接）不动，避免顺着链接
// 把产物写到另一个文件上。
static path_t case_variant_entry_name(const path_t& p)
{
    std::error_code ec;
    if (!std::filesystem::exists(iu_fs_path(p), ec) || ec)
        return path_t();
    const std::filesystem::path resolved = std::filesystem::weakly_canonical(iu_fs_path(p), ec);
    if (ec)
        return path_t();
    const path_t actual = iu_fs_path_w(resolved.filename());
    const path_t want = iu_fs_path_w(iu_fs_path(p).filename());
    const OrdinalLess less;
    const bool same_ci = !less(actual, want) && !less(want, actual);
    return (same_ci && actual != want) ? actual : path_t();
}

// 产物路径是否已在盘上存在（含原地覆盖时目标与输入同路的情况）
static bool output_path_exists(const path_t& p)
{
    std::error_code ec;
    return std::filesystem::exists(iu_fs_path(p), ec) && !ec;
}

// 重命名策略的产物路径：同目录下取第一个不存在的 <原主干>_<n><原扩展名>（n 从 1 起）
static path_t renamed_output_path(const path_t& p)
{
    const std::filesystem::path fp = iu_fs_path(p);
    const path_t stem = iu_fs_path_w(fp.stem());
    const path_t ext = iu_fs_path_w(fp.extension());
    for (int n = 1;; ++n)
    {
        const path_t cand = iu_fs_path_w(fp.parent_path()
            / iu_fs_path(stem + L"_" + std::to_wstring(n) + ext));
        if (!output_path_exists(cand))
            return cand;
    }
}

// 序列化重命名的产物名主干：目录内按自然序从 001 起编号，3 位补零，序号超过 999 时自然变 4 位
static std::wstring sequence_stem(int index)
{
    wchar_t buf[16];
    swprintf(buf, 16, L"%03d", index);
    return buf;
}

// 产物撞车守卫的门控（跑前守卫与运行期守卫共用同一判据）：「序列化重命名」与「删除输入文件」
// 都关时才拒绝撞车；任一打开即用户主动进入命名/清理模式，产物一律覆盖、不报错
static bool collision_guard_enabled(bool sequence, bool delete_input, OnExistMode on_exist)
{
    // 跳过/重命名下产物不会盖掉别的输入，也不报撞车错；只保留替换态的既有守卫
    return !sequence && !delete_input && on_exist == ON_EXIST_REPLACE;
}

// 工单 71：输入扩展名 → 编码器 token（jpeg/jpg → jpg；大小写不敏感）。
// 返回空串 = 不是本工具支持的图片扩展名（调用方已先经 ext_is_image 校验）
static path_t encoder_of_input_extension(const path_t& ext)
{
    path_t e = ext;
    std::transform(e.begin(), e.end(), e.begin(), ::towlower);
    if (e == PATHSTR("jpg") || e == PATHSTR("jpeg"))
        return PATHSTR("jpg");
    if (e == PATHSTR("png"))
        return PATHSTR("png");
    if (e == PATHSTR("webp"))
        return PATHSTR("webp");
    return path_t();
}

// 工单 71：本文件的输出格式 —— 产物扩展名与编码器（`-f same` 时逐文件跟随输入：扩展名保留输入拼写，
// 编码器把 jpeg 归一到 jpg）。run_files / AUTO 探测 / 跑前守卫三处共用这一处 ——
// 公式分叉的后果是静默写出与后缀不符的字节或产物名算错
struct OutputFormat
{
    path_t ext; // 产物扩展名（不含点）
    path_t enc; // 编码器（jpg/png/webp）
};

static OutputFormat output_format_of(const path_t& inpath, bool format_same, const path_t& format)
{
    OutputFormat f;
    if (!format_same)
    {
        f.ext = format;
        f.enc = format;
        return f;
    }
    f.ext = get_file_extension(iu_fs_path_w(iu_fs_path(inpath).filename()));
    f.enc = encoder_of_input_extension(f.ext);
    return f;
}

// ---- 产物提交：一张图 + 目标格式 → 落成产物 ----
// 编码器选择、同目录临时文件写入、删输入时机、改名、失败清理与原地覆盖都只在这里决定：
// 格式转换模式的 JPG 走 libjpeg-turbo，超分模式的 JPG 走 stb（见 ADR-0003）。
struct ProductCommitter
{
    struct Config
    {
        bool convert_only = false;  // 编码器选择：格式转换模式 JPG 走 libjpeg-turbo，超分模式走 stb
        int quality = -1;           // jpg/webp 质量
        int jpg_subsampling = 2;    // 转换模式 JPG 二次采样：0 = 4:4:4，1 = 4:2:2，2 = 4:2:0
        bool webp_lossless = false; // 转换模式 WebP 无损（开时忽略质量）
        bool delete_input = false;  // 改名之前删除输入文件（产物与输入同路径时跳过）
        OnExistMode on_exist = ON_EXIST_REPLACE; // 产物路径已存在时：替换/跳过/重命名
        bool verbose = false;
    };

    enum class Outcome
    {
        Ok,
        EncodeFailed, // 编码失败：未触碰文件系统
        WriteFailed,  // 写临时文件失败：已清掉可能落下的半截临时文件
        RenameFailed, // 改名失败：完整产物留在临时文件里
        Skipped       // 产物路径已存在且策略为跳过：未触碰文件系统
    };

    struct Report
    {
        Outcome outcome = Outcome::Ok;
        const char* error_msg = 0;        // 非 Ok 时交给调用方输出的失败文案
        path_t outpath;                   // 改名后的最终产物路径（原地覆盖可能改成盘上真实拼写）
        bool delete_input_failed = false; // 删除输入失败：只计 IO 失败，不中断
        bool overwrote_input = false;     // 产物路径与输入相同（原地覆盖）
    };

    Config cfg;

    explicit ProductCommitter(const Config& cfg_) : cfg(cfg_) {}

    static Config config_from(const RunOptions& opt)
    {
        Config c;
        c.convert_only = opt.convert_only;
        c.quality = opt.quality;
        c.jpg_subsampling = opt.jpg_subsampling;
        c.webp_lossless = opt.webp_lossless;
        c.delete_input = opt.delete_input;
        c.on_exist = opt.on_exist;
        c.verbose = opt.verbose;
        return c;
    }

    // 提交：编码 → 写同目录临时文件 → 删输入 → 改名 → 失败清理
    Report commit(const path_t& inpath, const path_t& outpath, const OutputFormat& fmt,
                  const ncnn::Mat& image) const
    {
        Report report;
        report.outpath = outpath;

        // 输出已存在时：跳过 / 重命名（替换直接沿原路径覆盖）；判据是写盘前目标路径已存在
        if (cfg.on_exist != ON_EXIST_REPLACE && output_path_exists(outpath))
        {
            if (cfg.on_exist == ON_EXIST_SKIP)
            {
                report.outcome = Outcome::Skipped;
                return report;
            }
            report.outpath = renamed_output_path(outpath);
        }

        MemBuffer encoded;
        if (!encode(image, fmt, encoded))
        {
            report.outcome = Outcome::EncodeFailed;
            report.error_msg = "encode image failed";
            return report;
        }

        // 写盘顺序固定为「同目录临时文件 → 删源（删除输入文件打开时）→ 改名成目标」：直接截断
        // 写目标时中断会留下半截图；先写临时文件则目标要么是旧内容、要么是完整的新产物。
        // 先删源再改名，改名失败时完整产物仍留在临时文件里。临时名固定为「目标名 + .iu-tmp」——
        // 不是图片扩展名，二次运行不会被当成输入。
        const path_t tmppath = report.outpath + L".iu-tmp";
        if (!write_file_wide(tmppath, encoded.data.data(), encoded.data.size()))
        {
            // 写盘失败（磁盘满 / 无权限 / 路径不可写）：清掉可能已落下的半截临时文件
            discard_temp(tmppath);
            report.outcome = Outcome::WriteFailed;
            report.error_msg = "cannot write output";
            return report;
        }

        // 删除输入文件 —— 在改名之前执行：改名失败时源已删，完整产物仍留在临时文件里（路径写进日志）。
        // 产物与输入同路径（原地覆盖）时跳过删除，否则删掉的就是马上要被覆盖的那个文件。
        // 删除失败只计入 IO 失败、不中断：当前文件照常改名落地，源图保持原样。
        if (cfg.delete_input)
        {
            if (path_equal_ci(report.outpath, inpath))
            {
                if (cfg.verbose)
                    log_err("input kept (output overwrites it): %s\n", iu_to_utf8(inpath).c_str());
            }
            else
            {
                std::error_code ec;
                std::filesystem::remove(iu_fs_path(inpath), ec);
                if (ec)
                {
                    log_err("cannot delete input: %s\n", iu_to_utf8(inpath).c_str());
                    report.delete_input_failed = true;
                }
                else if (cfg.verbose)
                {
                    log_err("deleted input: %s\n", iu_to_utf8(inpath).c_str());
                }
            }
        }

        // 改名成目标：同一目录内 rename，不跨盘搬运。失败时目标保持原样，临时文件保留（内容是完整
        // 产物，路径写进日志供手工恢复），该文件按 IO 失败计。
        // 目标已存在时改到它在盘上的真实名字上：否则原地覆盖会把源文件目录项的拼写改成本次 outpath
        // 的拼写（A.PNG + 同格式 → A.png），用户看到的名字被改而内容无误。
        {
            std::error_code rec;
            const path_t realname = case_variant_entry_name(report.outpath);
            if (!realname.empty())
                report.outpath = iu_fs_path_w(iu_fs_path(report.outpath).parent_path() / iu_fs_path(realname));
            std::filesystem::rename(iu_fs_path(tmppath), iu_fs_path(report.outpath), rec);
            if (rec)
            {
                log_err("temp file kept: %s\n", iu_to_utf8(tmppath).c_str());
                report.outcome = Outcome::RenameFailed;
                report.error_msg = "cannot write output";
                return report;
            }
        }

        report.overwrote_input = path_equal_ci(report.outpath, inpath);
        // 逐文件完成：事件模式经事件回调，命令行模式输出行协议行（UTF-8）
        if (event_mode())
            emit_file_event("file_done", inpath, report.outpath);
        else
            log_out("%s -> %s done\n", iu_to_utf8(inpath).c_str(), iu_to_utf8(report.outpath).c_str());
        return report;
    }

    // 编码器选择：格式转换模式走转换编码，超分模式走超分编码
    bool encode(const ncnn::Mat& image, const OutputFormat& fmt, MemBuffer& out) const
    {
        if (cfg.convert_only)
            return encode_convert(image, fmt, out);
        return encode_superres(image, fmt, out);
    }

    // 转换模式编码：JPG 走 libjpeg-turbo（质量/二次采样），PNG 压缩级别固定 6，WebP 支持无损
    bool encode_convert(const ncnn::Mat& image, const OutputFormat& fmt, MemBuffer& out) const
    {
        if (fmt.enc == PATHSTR("jpg"))
        {
            unsigned char* jbuf = 0;
            unsigned long jlen = 0;
            const bool ok = jpeg_encode_rgb((const unsigned char*)image.data, image.w, image.h,
                                            cfg.quality, cfg.jpg_subsampling, &jbuf, &jlen);
            if (ok)
            {
                out.data.assign(jbuf, jbuf + jlen);
                free(jbuf);
            }
            return ok;
        }
        if (fmt.enc == PATHSTR("png"))
        {
            const int prev_level = stbi_write_png_compression_level;
            stbi_write_png_compression_level = 6;
            const bool ok = stbi_write_png_to_func(stb_write_callback, &out, image.w, image.h,
                                                   image.elempack, image.data,
                                                   image.w * image.elempack) != 0;
            stbi_write_png_compression_level = prev_level;
            return ok;
        }
        // webp：质量或无损（无损开时忽略质量）
        return webp_encode((const unsigned char*)image.data, image.w, image.h,
                           image.elempack, (float)cfg.quality, cfg.webp_lossless, out.data);
    }

    // 超分模式编码：JPG/PNG 走 stb_image_write，WebP 走 libwebp（质量参数作用于 jpg/webp）
    bool encode_superres(const ncnn::Mat& image, const OutputFormat& fmt, MemBuffer& out) const
    {
        if (fmt.enc == PATHSTR("jpg"))
        {
            return stbi_write_jpg_to_func(stb_write_callback, &out, image.w, image.h,
                                          image.elempack, image.data, cfg.quality) != 0;
        }
        if (fmt.enc == PATHSTR("png"))
        {
            return stbi_write_png_to_func(stb_write_callback, &out, image.w, image.h,
                                          image.elempack, image.data,
                                          image.w * image.elempack) != 0;
        }
        return webp_encode((const unsigned char*)image.data, image.w, image.h,
                           image.elempack, (float)cfg.quality, false, out.data);
    }

    // 失败清理：只删写盘失败可能留下的半截临时文件。
    // 编码是纯内存操作、没写过 tmp，编码失败时不动它（那里可能是上次崩掉留下的完整产物）；
    // 成功时 rename 已把 tmp 带走；改名失败不清 —— 那时临时文件是完整产物。
    static void discard_temp(const path_t& tmppath)
    {
        std::error_code rec;
        std::filesystem::remove(iu_fs_path(tmppath), rec);
    }
};

// 直通缩放判定：目标尺寸模式下指定维度小于原图 → 跳过模型、等比缩放直达
static bool is_direct_resize(bool target_mode, bool target_is_width, int target_value, int w, int h)
{
    if (!target_mode)
        return false;
    const int orig_dim = target_is_width ? w : h;
    return target_value < orig_dim;
}

// 产物路径的唯一公式：out_base 已去掉扩展名（单文件为输入同目录 + 主干，目录为预构建的产物主干）。
// 单文件与目录、超分、后缀四态都收口到这里；file_denoise_seg 为本文件解析出的降噪段。
// 单文件没有输出文件夹可挂段：开（两者）按开（文件）处理，开（文件夹）按关处理。
static path_t product_path(const path_t& out_base, const NamingSegments& naming,
                           const std::wstring& file_denoise_seg, const path_t& file_ext,
                           bool direct_resize, SuffixMode suffix,
                           bool single_file, bool denoise_per_file)
{
    const SuffixMode mode = single_file
        ? (suffix_puts_segment_in_name(suffix) ? SUFFIX_FILE : SUFFIX_NONE)
        : suffix;
    if (mode == SUFFIX_NONE || mode == SUFFIX_FOLDER)
        return out_base + L"." + file_ext;
    if (mode == SUFFIX_BOTH)
        // 段在输出文件夹名上，产物文件名按 AUTO 逐文件档位补 -nN（直通缩放不写）
        return out_base + ((denoise_per_file && !direct_resize) ? file_denoise_seg : L"") + L"." + file_ext;
    // SUFFIX_FILE（含单文件的开（两者））
    if (direct_resize)
        return out_base + L"-(Resize)-" + naming.scale_seg + L"." + file_ext;
    return out_base + L"-(" + naming.display + L")" + file_denoise_seg + L"-" + naming.scale_seg + L"." + file_ext;
}

// 转换模式的产物路径：段固定为 -conv，无模型名/降噪档/倍率；目录仅开（文件）文件名带 -conv
static path_t convert_product_path(const path_t& out_base, SuffixMode suffix, bool single_file,
                                   const path_t& file_ext)
{
    const SuffixMode mode = single_file
        ? (suffix_puts_segment_in_name(suffix) ? SUFFIX_FILE : SUFFIX_NONE)
        : suffix;
    if (mode == SUFFIX_FILE)
        return out_base + L"-conv." + file_ext;
    return out_base + L"." + file_ext;
}

// 本文件降噪段：AUTO 写本文件解析出的档位；否则用批量档位段
static std::wstring file_denoise_seg_of(bool denoise_auto, int level, const NamingSegments& naming)
{
    return denoise_auto ? (L"-n" + std::to_wstring(level)) : naming.denoise_seg;
}

// 每文件处理计划：直通缩放判定与产物路径的唯一决策结果。
// 跑前守卫（未解码，w/h 传 0）与 run_files（解码后）都经 build_file_plan 得到。
struct FilePlan
{
    bool direct_resize = false; // 目标尺寸小于原图 → 直通缩放
    path_t outpath;             // 产物路径
};

static FilePlan build_file_plan(const path_t& out_base, int w, int h, int resolved_level,
                                const OutputFormat& fmt, const NamingSegments& naming,
                                const RunOptions& opt, bool single_file, bool denoise_per_file)
{
    FilePlan plan;
    if (opt.convert_only)
    {
        // 转换模式退化为恒等变换：不做直通缩放判定，产物段固定为 -conv
        plan.direct_resize = false;
        plan.outpath = convert_product_path(out_base, opt.suffix, single_file, fmt.ext);
        return plan;
    }
    const std::wstring file_denoise_seg = file_denoise_seg_of(opt.denoise_auto, resolved_level, naming);
    plan.direct_resize = opt.no_model || is_direct_resize(opt.target_mode, opt.target_is_width, opt.target_value, w, h);
    plan.outpath = product_path(out_base, naming, file_denoise_seg, fmt.ext, plan.direct_resize,
                                opt.suffix, single_file, denoise_per_file);
    return plan;
}

// 产物撞车判据（跑前守卫与运行期守卫共用）：
//   ① 产物撞上同批另一个输入文件；② 产物撞上已写出的产物。索引相同的「产物覆盖自己」放行。
enum class ProductCollision
{
    None = 0,
    AnotherInput = 1,
    AlreadyWritten = 2
};

static ProductCollision check_product_collision(
    const std::wstring& key, size_t self_index,
    const std::map<std::wstring, size_t, OrdinalLess>& inputs,
    const std::map<std::wstring, size_t, OrdinalLess>& products)
{
    auto in_it = inputs.find(key);
    if (in_it != inputs.end() && in_it->second != self_index)
        return ProductCollision::AnotherInput;
    if (products.find(key) != products.end())
        return ProductCollision::AlreadyWritten;
    return ProductCollision::None;
}

// ---- 文件流水线：解码 → 变换 → 提交 ----
// decode_file 解码；transform_file 变换（格式转换模式退化为恒等变换）；
// commit_file 调用 ProductCommitter 提交产物（取消检查点 → 编码 → 临时文件 → 删源 → 改名 → 失败清理）。

// 解码阶段产物：像素缓冲由调用方释放（malloc 分配）
struct DecodedImage
{
    unsigned char* pixels = 0;
    int w = 0;
    int h = 0;
    int c = 0;
};

// 单文件工作区：四阶段共用；outimage 可能引用 decoded.pixels 或 alpha_merged，缓冲生存期覆盖到编码写盘
struct FileWork
{
    const path_t* inpath = 0;
    OutputFormat fmt;
    DecodedImage decoded;
    bool has_alpha = false;
    std::vector<unsigned char> alpha_src;
    std::vector<unsigned char> alpha_merged;     // 生存期必须覆盖合并→编码→写盘
    std::vector<unsigned char> alpha_chain_in;   // alpha 过模型时的 3 通道复制缓冲
    std::vector<unsigned char> alpha_chain_out;  // alpha 模型输出取第 0 通道后的单通道缓冲
    ncnn::Mat outimage;
    int file_denoise = 0;
    path_t outpath;
    bool use_engine = false;
    std::vector<int> plan;
};

// 阶段结果：Ok = 继续；Failed = 已记账（fail）并推进进度，处理下一个文件；Cancelled = 返回已取消
enum class StageResult
{
    Ok,
    Failed,
    Cancelled
};

// 顺序流水：解码 → 变换 → 编码 → 提交（进度行输出到 stdout）
// 引擎类只需提供 process(in, out) const；模板避免多套重复代码
template <typename Engine>
struct FilePipeline
{
    Engine* engine;
    const std::wstring& models_dir;
    const ModelInfo& mi;
    const std::vector<path_t>& input_files;
    const std::vector<path_t>& output_files;
    const bool single_file;
    const bool denoise_per_file;
    const int denoise_level;
    const std::vector<int>& probed_levels;
    const NamingSegments& naming;
    const RunOptions& opt;
    ProductCommitter committer;

    int total = 0;
    int done = 0;
    int infer_failures = 0;
    int io_failures = 0;
    int skipped = 0; // 输出已存在且策略为跳过：不计失败、进度照常推进
    // 开（文件夹）+ 单文件没有输出文件夹可挂段，产物就是源文件本身（同格式即原地覆盖）→ 结尾提示一句
    path_t overwrote_input; // 空 = 没有发生原地覆盖；非空 = 被覆盖的那个输入路径

    // 当前已加载的模型倍数与降噪档（尺寸模式可能按文件切换倍数；AUTO 会按文件切换降噪档）
    // 两者任一变化都必须重载权重：只比较倍数会让“上一文件非零档、本文件 0 档”沿用旧变体出图，
    // 而命名与配置却按本文件档位写
    int loaded_scale = -1;
    int loaded_denoise = -1;
    path_t cur_param, cur_bin;
    int cur_prepad = 0;

    // 本轮已写出的产物路径（规范化 + 大小写不敏感）→ 输入序号，防两个输入写同一路径
    std::map<std::wstring, size_t, OrdinalLess> written;
    // 本批输入的规范化路径 → 序号（运行期「产物撞上同批另一个输入」的判据，键与跑前守卫同一个）
    std::map<std::wstring, size_t, OrdinalLess> input_index;

    FilePipeline(Engine* engine_, const std::wstring& models_dir_, const ModelInfo& mi_,
                 const std::vector<path_t>& input_files_, const std::vector<path_t>& output_files_,
                 bool single_file_, bool denoise_per_file_, int denoise_level_,
                 const std::vector<int>& probed_levels_, const NamingSegments& naming_,
                 const RunOptions& opt_)
        : engine(engine_), models_dir(models_dir_), mi(mi_), input_files(input_files_),
          output_files(output_files_), single_file(single_file_), denoise_per_file(denoise_per_file_),
          denoise_level(denoise_level_), probed_levels(probed_levels_), naming(naming_), opt(opt_),
          committer(ProductCommitter::config_from(opt_))
    {
        total = (int)input_files.size();
        for (size_t k = 0; k < input_files.size(); k++)
            input_index[canonical_path_key(input_files[k])] = k;
    }

    void advance_progress()
    {
        done++;
        if (event_mode())
            emit_progress_event(done, total);
        else
            log_out("progress %d/%d\n", done, total);
    }

    // 单文件失败：code 为稳定错误码；msg 为命令行与 stderr 的人读文案
    void fail(bool inference_failure, const char* code, const char* msg, const path_t& path)
    {
        if (event_mode())
            emit_file_failed_event(code, path, std::string(msg) + ": " + iu_to_utf8(path));
        else
            log_err("%s: %s\n", msg, iu_to_utf8(path).c_str());
        if (inference_failure)
            infer_failures++;
        else
            io_failures++;
        advance_progress();
    }

    // 阶段 1：解码 —— 读入整个输入文件，webp 优先，其余交给 stb；顺带确定本文件输出格式
    bool decode_file(int i, FileWork& w)
    {
        w.inpath = &input_files[i];

        FILE* fp = iu_fopen(*w.inpath, "rb");
        if (!fp)
        {
            fail(false, "input_open_failed", "cannot open input", *w.inpath);
            return false;
        }

        fseek(fp, 0, SEEK_END);
        long length = ftell(fp);
        rewind(fp);
        // ftell / malloc 都必须校验：文件不可定位或内存不足时，
        // 原先会直接 fread(NULL) 造成访问违例（宿主进程级崩溃）
        unsigned char* filedata = length > 0 ? (unsigned char*)malloc((size_t)length) : 0;
        if (!filedata)
        {
            fclose(fp);
            fail(false, "input_read_failed", "cannot read input", *w.inpath);
            return false;
        }
        size_t rd = fread(filedata, 1, length, fp);
        fclose(fp);
        if (rd != (size_t)length)
        {
            fail(false, "input_read_failed", "cannot read input", *w.inpath);
            free(filedata);
            return false;
        }

        // webp（RIFF....WEBP 魔数）优先，其余交给 stb（jpg/png 自动识别）
        if (length > 12 && memcmp(filedata, "RIFF", 4) == 0 && memcmp(filedata + 8, "WEBP", 4) == 0)
        {
            w.decoded.pixels = webp_load(filedata, (int)length, &w.decoded.w, &w.decoded.h, &w.decoded.c);
        }
        if (!w.decoded.pixels)
        {
            w.decoded.pixels = stbi_load_from_memory(filedata, (int)length, &w.decoded.w, &w.decoded.h, &w.decoded.c, 0);
        }
        free(filedata);
        if (!w.decoded.pixels)
        {
            fail(false, "decode_failed", "decode image failed", *w.inpath);
            return false;
        }

        // 本文件的产物扩展名与编码器：`-f same` 时逐文件跟随输入
        // （扩展名保留输入拼写：`.jpeg` 产物就叫 `.jpeg`；编码器把 jpeg 归一到 jpg）
        w.fmt = output_format_of(*w.inpath, opt.format_same, opt.format);
        return true;
    }

    // 阶段 2：变换 —— 通道归一 → 计划与命名 → 恒等变换 / 推理链 / 直通缩放 → alpha 合成
    StageResult transform_file(int i, FileWork& w)
    {
        const bool identity = opt.convert_only; // 格式转换模式退化为恒等变换：不推理、不改尺寸、不降噪
        if (identity)
        {
            if (!normalize_channels_convert(w))
                return StageResult::Failed;
        }
        else if (!prepare_superres_channels(w))
        {
            return StageResult::Failed;
        }

        if (opt.verbose)
        {
            log_err("loaded %s (%dx%d)\n", iu_to_utf8(*w.inpath).c_str(), w.decoded.w, w.decoded.h);
        }

        if (!prepare_plan(i, w, identity))
            return StageResult::Failed;

        if (identity)
        {
            // 恒等变换：解码缓冲直接作为输出图（按目标通道数）
            w.outimage = ncnn::Mat(w.decoded.w, w.decoded.h, (void*)w.decoded.pixels, (size_t)w.decoded.c, w.decoded.c);
            return StageResult::Ok;
        }

        const StageResult main_result = w.use_engine ? transform_by_engine(w) : transform_by_direct_resize(w);
        if (main_result != StageResult::Ok)
            return main_result;

        // alpha 合成（RGB 超分结果 + 同步放大的 alpha → RGBA）
        if (w.has_alpha)
            return merge_alpha(w);
        return StageResult::Ok;
    }

    // 转换模式的通道归一：按目标编码器决定透明通道保留还是铺白底
    bool normalize_channels_convert(FileWork& w)
    {
        const bool target_keeps_alpha =
            (w.fmt.enc == PATHSTR("png") && opt.png_keep_alpha) || w.fmt.enc == PATHSTR("webp");
        if (w.decoded.c == 4 && !target_keeps_alpha)
        {
            unsigned char* rgb = flatten_alpha_to_white(w.decoded.pixels, w.decoded.w, w.decoded.h);
            if (!rgb)
            {
                free(w.decoded.pixels);
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            free(w.decoded.pixels);
            w.decoded.pixels = rgb;
            w.decoded.c = 3;
        }
        else if (w.decoded.c == 2 && target_keeps_alpha)
        {
            unsigned char* rgba = gray_to_rgba(w.decoded.pixels, w.decoded.w, w.decoded.h);
            if (!rgba)
            {
                free(w.decoded.pixels);
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            free(w.decoded.pixels);
            w.decoded.pixels = rgba;
            w.decoded.c = 4;
        }
        else if (w.decoded.c == 1 || w.decoded.c == 2)
        {
            unsigned char* rgb = gray_to_rgb(w.decoded.pixels, w.decoded.w, w.decoded.h, w.decoded.c);
            if (!rgb)
            {
                free(w.decoded.pixels);
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            free(w.decoded.pixels);
            w.decoded.pixels = rgb;
            w.decoded.c = 3;
        }
        return true;
    }

    // 超分模式的输入通道归一：PNG/WebP 输出保留并拆分 alpha 供同链放大；JPG 输出与白底合成；灰度转 RGB
    bool prepare_superres_channels(FileWork& w)
    {
        if (w.decoded.c == 4 && w.fmt.enc != PATHSTR("jpg"))
        {
            w.has_alpha = true;
            w.alpha_src.resize((size_t)w.decoded.w * w.decoded.h);
            for (int k = 0; k < w.decoded.w * w.decoded.h; k++)
                w.alpha_src[k] = w.decoded.pixels[(size_t)k * 4 + 3];
            unsigned char* rgb = (unsigned char*)malloc((size_t)w.decoded.w * w.decoded.h * 3);
            if (!rgb)
            {
                free(w.decoded.pixels); // OOM 路径同样要释放已解码缓冲
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            for (int k = 0; k < w.decoded.w * w.decoded.h; k++)
                memcpy(rgb + (size_t)k * 3, w.decoded.pixels + (size_t)k * 4, 3);
            free(w.decoded.pixels);
            w.decoded.pixels = rgb;
            w.decoded.c = 3;
            return true;
        }
        if (w.decoded.c == 4)
        {
            unsigned char* rgb = flatten_alpha_to_white(w.decoded.pixels, w.decoded.w, w.decoded.h);
            if (!rgb)
            {
                free(w.decoded.pixels); // 助手失败时不接管入参，调用方负责释放
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            w.decoded.pixels = rgb;
            w.decoded.c = 3;
            return true;
        }
        if (w.decoded.c == 1 || w.decoded.c == 2)
        {
            unsigned char* rgb = gray_to_rgb(w.decoded.pixels, w.decoded.w, w.decoded.h, w.decoded.c);
            if (!rgb)
            {
                free(w.decoded.pixels); // 同上
                w.decoded.pixels = 0;
                fail(false, "out_of_memory", "out of memory", *w.inpath);
                return false;
            }
            w.decoded.pixels = rgb;
            w.decoded.c = 3;
        }
        return true;
    }

    // 计划与命名：档位解析 → 每文件产物路径 → 运行期撞车守卫
    bool prepare_plan(int i, FileWork& w, bool identity)
    {
        // 档位解析：AUTO 复用跑前探测结果，未探测的文件按解码像素估计
        w.file_denoise = denoise_level;
        if (opt.denoise_auto && !identity)
        {
            const bool has_probed = i < (int)probed_levels.size() && probed_levels[i] >= 0;
            w.file_denoise = has_probed ? probed_levels[i]
                                        : resolve_denoise_level(true, denoise_level, w.decoded.pixels, w.decoded.w, w.decoded.h);
            if (opt.verbose)
                log_err("denoise: auto resolved level=%d\n", w.file_denoise);
        }

        // 产物路径主干：单文件为输入同目录 + 主干，目录为跑前预构建
        path_t out_base;
        if (single_file)
        {
            std::filesystem::path in = iu_fs_path(*w.inpath);
            // 序列化重命名：单文件输入的产物编号恒为 001（本目录只处理它一张）
            const std::wstring stem = opt.sequence ? sequence_stem(1) : iu_fs_path_w(in.stem());
            out_base = iu_fs_path_w(in.parent_path() / iu_fs_path(stem));
        }
        else
        {
            out_base = output_files[i];
        }

        // 每文件计划：档位、直通缩放、后缀四态与产物路径的唯一来源
        const FilePlan file_plan = build_file_plan(out_base, w.decoded.w, w.decoded.h, w.file_denoise,
                                                   w.fmt, naming, opt, single_file, denoise_per_file);
        w.use_engine = !identity && !file_plan.direct_resize;
        w.outpath = file_plan.outpath;

        // 本文件要跑的原生档序列：倍率模式固定单轮；目标尺寸模式按计划多轮，放大全部交给模型
        if (w.use_engine)
        {
            if (opt.target_mode)
            {
                const int orig_dim = opt.target_is_width ? w.decoded.w : w.decoded.h;
                w.plan = plan_native_scales(mi, (double)opt.target_value / (double)orig_dim);
            }
            if (w.plan.empty())
            {
                // 倍率模式固定单轮 run_scale；目标尺寸模式倍率 ≤ 1（如 --width 等于原宽）
                // 时计划为空，用最小原生档跑一轮再缩回目标
                w.plan.push_back(opt.target_mode ? mi.scales.front() : opt.run_scale);
            }
        }

        // 运行期守卫：产物名在跑前算不准的那几路由这里兜底，两条判据与跑前守卫同口径，
        // 命中都拒绝写盘、按 IO 失败计（静默覆盖的代价是产物被丢、或源图未处理就被盖掉，日志却两行都成功）。
        //   ① 产物撞上**同批另一个输入文件** —— 跑前守卫在「逐文件档位」与「开（文件）+ 目标尺寸」
        //      两路整块跳过，这里补上；
        //   ② 产物与**已写出的产物**同路 —— 如 AUTO 逐文件档位下两个同名输入解析出同一档位。
        // 每个序号只过一次本循环：①比序号即排除「产物覆盖自己」，②命中即必是别的输入写的。
        // 门控与跑前守卫同一判据（collision_guard_enabled）：「序列化重命名」与「删除输入文件」
        // 都关时才拒绝；任一打开即用户主动进入命名/清理模式，一律覆盖、不报错。
        if (collision_guard_enabled(opt.sequence, opt.delete_input, opt.on_exist))
        {
            const std::wstring key = canonical_path_key(w.outpath);
            const ProductCollision collision = check_product_collision(key, (size_t)i, input_index, written);
            if (collision == ProductCollision::AnotherInput)
            {
                fail(false, "output_path_is_input", "output path is another input file", w.outpath);
                return false;
            }
            if (collision == ProductCollision::AlreadyWritten)
            {
                fail(false, "output_path_already_written", "output path already written by another input", w.outpath);
                return false;
            }
            written[key] = (size_t)i;
        }
        return true;
    }

    // 推理链：按计划逐轮跑模型；每轮确保权重与档位跟当轮原生档匹配。
    // 轮与轮之间不插值，放大完全由模型完成（对齐 waifu2x 的循环放大 + 收尾缩小）。
    bool run_chain(FileWork& w, ncnn::Mat& cur)
    {
        for (size_t pi = 0; pi < w.plan.size(); ++pi)
        {
            // 检查点：当前文件每轮模型推理前
            if (cancel_requested())
                return false;
            const int s = w.plan[pi];
            if (s != loaded_scale || w.file_denoise != loaded_denoise)
            {
                if (!resolve_model_files(models_dir, mi, s, w.file_denoise, cur_param, cur_bin, cur_prepad))
                {
                    log_err("model %s has no denoise level %d\n", mi.id.c_str(), w.file_denoise);
                    fail(true, "model_load_failed", "model load failed", *w.inpath);
                    return false;
                }
                if (engine->load_files(cur_param, cur_bin) != 0)
                {
                    log_err("model files: %s\n", iu_to_utf8(cur_param).c_str());
                    fail(true, "model_load_failed", "model load failed", *w.inpath);
                    return false;
                }
                loaded_scale = s;
                loaded_denoise = w.file_denoise;
                if (opt.verbose)
                {
                    // verbose 要能看出解析出的档位最终落到哪个模型变体文件
                    log_err("engine loaded scale=%dx denoise=%d prepad=%d\n", s, w.file_denoise, cur_prepad);
                    log_err("model variant: %s\n", iu_to_utf8(cur_param).c_str());
                }
            }
            engine->configure(s, w.file_denoise, opt.tilesize, cur_prepad);
            if (opt.verbose && w.plan.size() > 1)
            {
                log_err("pass %d/%d scale=%dx\n", (int)pi + 1, (int)w.plan.size(), s);
            }

            ncnn::Mat next(cur.w * s, cur.h * s, (size_t)3, 3);
            if (engine->process(cur, next) != 0 || next.empty())
            {
                // 各引擎实现内部仍以 return 0 为主（extract 失败不上报），
                // 这里补一道出口校验：推理没产出就按失败计，避免静默写出坏图
                fail(true, "inference_failed", "inference failed", *w.inpath);
                return false;
            }
            // 检查点：每轮推理结束后、编码写盘前
            if (cancel_requested())
                return false;
            cur = next; // ncnn::Mat 带引用计数，赋值即接管
        }
        return true;
    }

    // 变换：模型推理链（目标尺寸模式再收尾缩小到精确值）
    StageResult transform_by_engine(FileWork& w)
    {
        ncnn::Mat cur(w.decoded.w, w.decoded.h, (void*)w.decoded.pixels, (size_t)3, 3); // 首轮输入为解码缓冲（非拥有）
        const bool chain_ok = run_chain(w, cur);
        free(w.decoded.pixels);
        w.decoded.pixels = 0;
        if (!chain_ok)
        {
            if (cancel_requested())
                return StageResult::Cancelled;
            return StageResult::Failed;
        }

        if (!opt.target_mode)
        {
            w.outimage = cur;
            return StageResult::Ok;
        }

        // 精确 resize 到目标（宽/高按指定维度，另一维度等比）
        int exact_w, exact_h;
        if (opt.target_is_width)
        {
            exact_w = opt.target_value;
            exact_h = std::max(1, (int)((double)w.decoded.h * opt.target_value / w.decoded.w + 0.5));
        }
        else
        {
            exact_h = opt.target_value;
            exact_w = std::max(1, (int)((double)w.decoded.w * opt.target_value / w.decoded.h + 0.5));
        }
        if (cur.w == exact_w && cur.h == exact_h)
        {
            w.outimage = cur;
            return StageResult::Ok;
        }
        if (!resize_rgb(cur, w.outimage, exact_w, exact_h, 3, opt.down_filter))
        {
            fail(false, "resize_failed", "resize failed", *w.inpath);
            return StageResult::Failed;
        }
        return StageResult::Ok;
    }

    // 变换：直通缩放（跳过推理，等比缩放直达目标）
    StageResult transform_by_direct_resize(FileWork& w)
    {
        int exact_w, exact_h;
        if (!opt.target_mode)
        {
            // 无模型模式（仅插值缩放）：按倍率直接插值
            exact_w = std::max(1, (int)((double)w.decoded.w * opt.scale_arg + 0.5));
            exact_h = std::max(1, (int)((double)w.decoded.h * opt.scale_arg + 0.5));
        }
        else if (opt.target_is_width)
        {
            exact_w = opt.target_value;
            exact_h = std::max(1, (int)((double)w.decoded.h * opt.target_value / w.decoded.w + 0.5));
        }
        else
        {
            exact_h = opt.target_value;
            exact_w = std::max(1, (int)((double)w.decoded.w * opt.target_value / w.decoded.h + 0.5));
        }
        ncnn::Mat inimage(w.decoded.w, w.decoded.h, (void*)w.decoded.pixels, (size_t)3, 3);
        if (!resize_rgb(inimage, w.outimage, exact_w, exact_h, 3, opt.down_filter))
        {
            fail(false, "resize_failed", "resize failed", *w.inpath);
            free(w.decoded.pixels);
            w.decoded.pixels = 0;
            return StageResult::Failed;
        }
        free(w.decoded.pixels);
        w.decoded.pixels = 0;
        return StageResult::Ok;
    }

    // alpha 合成：alpha 也走同一条模型放大链，收尾同样只做缩小
    // （插值放大会在透明边缘留下光晕/振铃）
    StageResult merge_alpha(FileWork& w)
    {
        ncnn::Mat alpha_out;
        if (w.use_engine)
        {
            w.alpha_chain_in.resize((size_t)w.decoded.w * w.decoded.h * 3);
            for (size_t k = 0; k < (size_t)w.decoded.w * w.decoded.h; ++k)
            {
                const unsigned char a = w.alpha_src[k];
                w.alpha_chain_in[k * 3] = a;
                w.alpha_chain_in[k * 3 + 1] = a;
                w.alpha_chain_in[k * 3 + 2] = a;
            }
            ncnn::Mat alpha_cur(w.decoded.w, w.decoded.h, w.alpha_chain_in.data(), (size_t)3, 3);
            if (!run_chain(w, alpha_cur))
            {
                if (cancel_requested())
                    return StageResult::Cancelled;
                return StageResult::Failed;
            }

            // 取第 0 通道 → 单通道，再缩到输出尺寸（永远不是放大）
            w.alpha_chain_out.resize((size_t)alpha_cur.w * alpha_cur.h);
            const unsigned char* ap = (const unsigned char*)alpha_cur.data;
            for (size_t k = 0; k < w.alpha_chain_out.size(); ++k)
            {
                w.alpha_chain_out[k] = ap[k * 3];
            }
            ncnn::Mat alpha_native(alpha_cur.w, alpha_cur.h, w.alpha_chain_out.data(), (size_t)1, 1);
            if (alpha_native.w == w.outimage.w && alpha_native.h == w.outimage.h)
            {
                alpha_out = alpha_native;
            }
            else if (!resize_rgb(alpha_native, alpha_out, w.outimage.w, w.outimage.h, 1, opt.down_filter))
            {
                fail(false, "resize_failed", "resize failed", *w.inpath);
                return StageResult::Failed;
            }
        }
        else
        {
            // 直通缩放：不跑模型，alpha 与 RGB 同样只做缩小
            ncnn::Mat alpha_in(w.decoded.w, w.decoded.h, (void*)w.alpha_src.data(), (size_t)1, 1);
            if (!resize_rgb(alpha_in, alpha_out, w.outimage.w, w.outimage.h, 1, opt.down_filter))
            {
                fail(false, "resize_failed", "resize failed", *w.inpath);
                return StageResult::Failed;
            }
        }
        w.alpha_merged.resize((size_t)w.outimage.w * w.outimage.h * 4);
        const unsigned char* rgbp = (const unsigned char*)w.outimage.data;
        for (int k = 0; k < w.outimage.w * w.outimage.h; k++)
        {
            w.alpha_merged[(size_t)k * 4] = rgbp[(size_t)k * 3];
            w.alpha_merged[(size_t)k * 4 + 1] = rgbp[(size_t)k * 3 + 1];
            w.alpha_merged[(size_t)k * 4 + 2] = rgbp[(size_t)k * 3 + 2];
            w.alpha_merged[(size_t)k * 4 + 3] = ((const unsigned char*)alpha_out.data)[k];
        }
        w.outimage = ncnn::Mat(w.outimage.w, w.outimage.h, (void*)w.alpha_merged.data(), (size_t)4, 4);
        return StageResult::Ok;
    }

    // 阶段 3：提交 —— 取消检查点 → 产物提交模块（编码器选择、临时文件、删源、改名、失败清理）
    StageResult commit_file(FileWork& w)
    {
        // 检查点：编码写盘前（直通缩放、alpha 合并等不经过推理的路径也在此兜住）
        if (cancel_requested())
        {
            free(w.decoded.pixels);
            w.decoded.pixels = 0;
            return StageResult::Cancelled;
        }

        // 转换模式的解码缓冲由编码阶段持有；超分模式已在变换阶段释放
        const ProductCommitter::Report report = committer.commit(*w.inpath, w.outpath, w.fmt, w.outimage);
        free(w.decoded.pixels);
        w.decoded.pixels = 0;
        w.outpath = report.outpath;

        // 输出已存在且策略为跳过：不写盘、不删输入、不计失败，进度照常推进
        if (report.outcome == ProductCommitter::Outcome::Skipped)
        {
            ++skipped;
            if (event_mode())
                emit_file_event("file_skipped", *w.inpath, report.outpath);
            else
                log_out("%s -> %s skipped (exists)\n",
                    iu_to_utf8(*w.inpath).c_str(), iu_to_utf8(report.outpath).c_str());
            advance_progress();
            return StageResult::Ok;
        }
        if (report.outcome != ProductCommitter::Outcome::Ok)
        {
            const char* code = report.outcome == ProductCommitter::Outcome::EncodeFailed
                ? "encode_failed" : "output_write_failed";
            fail(false, code, report.error_msg, w.outpath);
            return StageResult::Failed;
        }
        if (report.delete_input_failed)
            io_failures++;
        if (report.overwrote_input && single_file && opt.suffix == SUFFIX_FOLDER)
            overwrote_input = *w.inpath;

        advance_progress();
        return StageResult::Ok;
    }

    int run()
    {
        for (int i = 0; i < total; i++)
        {
            // 检查点：每个文件开始处理前
            if (cancel_requested())
                return EXIT_CANCELLED;

            FileWork w;
            if (!decode_file(i, w))
                continue;

            const StageResult transformed = transform_file(i, w);
            if (transformed == StageResult::Cancelled)
                return EXIT_CANCELLED;
            if (transformed == StageResult::Failed)
                continue;

            const StageResult committed = commit_file(w);
            if (committed == StageResult::Cancelled)
                return EXIT_CANCELLED;
        }

        if (event_mode())
            emit_task_done_event();
        else
            log_out("done\n");

        // 覆盖不可撤销，按四态口径在输出日志最末尾提示（只在确实原地覆盖时出现）
        if (!overwrote_input.empty())
            log_out("output overwrote the input file: %s\n", iu_to_utf8(overwrote_input).c_str());

        if (skipped > 0)
            log_out("skipped %d (output exists)\n", skipped);

        if (infer_failures > 0)
        {
            log_err("finished with %d inference failures\n", infer_failures);
            return EXIT_INFER;
        }
        if (io_failures > 0)
        {
            log_err("finished with %d io failures\n", io_failures);
            return EXIT_IO;
        }
        return EXIT_OK;
    }
};

template <typename Engine>
static int run_files(Engine* engine, const std::wstring& models_dir, const ModelInfo& mi,
                     const std::vector<path_t>& input_files, const std::vector<path_t>& output_files,
                     bool single_file, bool denoise_per_file, int denoise_level,
                     const std::vector<int>& probed_levels,
                     const NamingSegments& naming, const RunOptions& opt)
{
    FilePipeline<Engine> pipeline(engine, models_dir, mi, input_files, output_files, single_file,
                                  denoise_per_file, denoise_level, probed_levels, naming, opt);
    return pipeline.run();
}

// ---- argv → 运行计划：解析、校验、命名段与运行选项（纯函数：不读盘、不探测 GPU、不加载模型权重） ----
// 解析产物：各开关原值 + 开关是否出现（尺寸模式互斥要看出现与否，不看值）
struct CliArgs
{
    path_t inputpath;
    path_t model_id = PATHSTR("waifu2x_upconv_7_art");
    path_t models_dir = PATHSTR("models");
    bool models_dir_given = false;
    double scale_arg = 2.0;
    bool scale_given = false;
    bool width_given = false;
    bool height_given = false;
    int target_value = 0;
    bool target_is_width = true;
    path_t format = PATHSTR("jpg");
    bool format_same = false; // -f same：逐文件跟随输入格式
    int quality = 90;
    int tilesize_arg = 0;
    int gpuid_arg = -1000; // -1000 = auto
    int denoise_level = 0;
    int down_filter = RF_LANCZOS3; // 降采样滤镜，默认 Lanczos
    SuffixMode suffix = SUFFIX_BOTH; // 四态：段落在输出文件夹名上还是产物文件名上（默认两者）
    bool delete_input = false; // 写成完整 tmp 后、改名成目标前删除
    bool sequence = false;     // 序列化重命名：产物名主干换成按自然序发的编号
    bool denoise_auto = false; // AUTO：按文件伪影估计自动选档
    bool convert_only = false; // 只转换不超分：不加载模型、不改尺寸，只解码后按 -f 目标格式重编码
    OnExistMode on_exist = ON_EXIST_REPLACE; // 输出已存在时：替换默认 / 跳过 / 重命名
    int jpg_subsampling = 2;   // 转换模式 JPG 二次采样：0 = 4:4:4，1 = 4:2:2，2 = 4:2:0
    bool png_keep_alpha = true; // 转换模式 PNG 保留透明通道（false = 铺白底）
    bool webp_lossless = false; // 转换模式 WebP 无损（开时忽略 -q）
    bool verbose = false;
    bool target_mode = false; // 目标尺寸模式（--width/--height 且非转换模式）
};

// 校验错误收集：错误行逐条按原顺序保存（每条对应一次日志回调），code 取首条错误的稳定错误码
struct ValidationErrors
{
    std::vector<std::string> lines; // 已格式化、含结尾换行的错误行
    std::string code;               // 首条错误的稳定错误码（见 engine_api.h）

    // err_code 为空串表示该行是上一条错误的续行，不设置错误码
    void add(const char* err_code, const char* fmt, ...)
    {
        if (err_code && err_code[0] && code.empty())
            code = err_code;
        va_list ap;
        va_start(ap, fmt);
        va_list ap2;
        va_copy(ap2, ap);
        const int n = vsnprintf(NULL, 0, fmt, ap2);
        va_end(ap2);
        if (n > 0)
        {
            std::string s((size_t)n, '\0');
            vsnprintf(&s[0], (size_t)n + 1, fmt, ap);
            lines.push_back(s);
        }
        va_end(ap);
    }
};

// 解析与前置校验的结果：错误逐条按原顺序收集（每条对应一次日志回调），由调用方原样输出
struct CliParse
{
    bool has_args = false;   // 解析与前置校验全部通过
    int exit_code = EXIT_OK; // has_args=false 时的退出码
    bool usage_only = false; // -h：只打印用法并返回 EXIT_OK
    bool print_usage = false; // 报错后是否附打印用法
    ValidationErrors errors;
    CliArgs args;
};

// 目标尺寸严格整数解析（--width / --height）：允许首尾空白与可选正负号，只接受十进制数字，
// 超出 int 范围视为非法；非法返回 0，由后续「目标尺寸必须 > 0」统一报 invalid_target_size
static int parse_target_size(const wchar_t* s)
{
    if (!s)
        return 0;
    while (*s && std::iswspace((wint_t)*s))
        ++s;
    bool neg = false;
    if (*s == L'+' || *s == L'-')
    {
        neg = (*s == L'-');
        ++s;
    }
    if (*s < L'0' || *s > L'9')
        return 0;
    long long v = 0;
    while (*s >= L'0' && *s <= L'9')
    {
        v = v * 10 + (*s - L'0');
        if (v > (long long)INT_MAX + 1)
            return 0;
        ++s;
    }
    while (*s && std::iswspace((wint_t)*s))
        ++s;
    if (*s != L'\0')
        return 0;
    if (neg)
        v = -v;
    if (v < INT_MIN || v > INT_MAX)
        return 0;
    return (int)v;
}

static CliParse parse_cli(int argc, const wchar_t* const* argv)
{
    CliParse r;
    CliArgs& args = r.args;
    for (int i = 1; i < argc; i++)
    {
        const wchar_t* a = argv[i];
        if (wcscmp(a, L"-i") == 0 && i + 1 < argc)
        {
            args.inputpath = argv[++i];
        }
        else if (wcscmp(a, L"-m") == 0 && i + 1 < argc)
        {
            args.model_id = argv[++i];
        }
        else if (wcscmp(a, L"-s") == 0 && i + 1 < argc)
        {
            args.scale_arg = wcstod(argv[++i], NULL);
            args.scale_given = true;
        }
        else if (wcscmp(a, L"--width") == 0 && i + 1 < argc)
        {
            args.target_value = parse_target_size(argv[++i]);
            args.width_given = true;
            args.target_is_width = true;
        }
        else if (wcscmp(a, L"--height") == 0 && i + 1 < argc)
        {
            args.target_value = parse_target_size(argv[++i]);
            args.height_given = true;
            args.target_is_width = false;
        }
        else if (wcscmp(a, L"--denoise") == 0 && i + 1 < argc)
        {
            std::wstring d = argv[++i];
            if (d == L"none") args.denoise_level = 0;
            else if (d == L"low") args.denoise_level = 1;
            else if (d == L"mid") args.denoise_level = 2;
            else if (d == L"high") args.denoise_level = 3;
            else if (d == L"auto") args.denoise_auto = true;
            else
            {
                r.errors.add("invalid_denoise", "invalid --denoise level (auto/none/low/mid/high)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
        }
        else if (wcscmp(a, L"--down-filter") == 0 && i + 1 < argc)
        {
            std::wstring df = argv[++i];
            int found = -1;
            for (int k = 0; k < kDownFilterCount; ++k)
            {
                if (df == kDownFilterNames[k])
                {
                    found = k;
                    break;
                }
            }
            if (found < 0)
            {
                r.errors.add("invalid_down_filter", "invalid --down-filter (lanczos/catmullrom/bicubic/box)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
            args.down_filter = found;
        }
        else if (wcscmp(a, L"-f") == 0 && i + 1 < argc)
        {
            std::wstring f = argv[++i];
            if (f == L"same") // 逐文件跟随输入格式
            {
                // 末次生效：`-f bad -f same` 里最后一个参数是 same，就该按 same 跑 ——
                // format 归位默认值，否则校验会拿前一个非法值报 EXIT_PARAM
                args.format_same = true;
                args.format = PATHSTR("jpg");
            }
            else
            {
                // 末次生效（与其它标量项一致）：`-f same -f jpg` 不该让后一个被静默忽略
                args.format_same = false;
                args.format = f;
            }
        }
        else if (wcscmp(a, L"-q") == 0 && i + 1 < argc)
        {
            args.quality = iu_wtoi(argv[++i]);
        }
        else if (wcscmp(a, L"-t") == 0 && i + 1 < argc)
        {
            args.tilesize_arg = iu_wtoi(argv[++i]);
        }
        else if (wcscmp(a, L"-g") == 0 && i + 1 < argc)
        {
            args.gpuid_arg = iu_wtoi(argv[++i]);
        }
        else if (wcscmp(a, L"--models-dir") == 0 && i + 1 < argc)
        {
            args.models_dir = argv[++i];
            args.models_dir_given = true;
        }
        else if (wcscmp(a, L"--suffix") == 0 && i + 1 < argc)
        {
            std::wstring m = argv[++i];
            if (m == L"both") args.suffix = SUFFIX_BOTH;
            else if (m == L"folder") args.suffix = SUFFIX_FOLDER;
            else if (m == L"file") args.suffix = SUFFIX_FILE;
            else if (m == L"none") args.suffix = SUFFIX_NONE;
            else
            {
                r.errors.add("invalid_suffix", "invalid --suffix value (both/folder/file/none)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
        }
        else if (wcscmp(a, L"--no-rename") == 0)
        {
            args.suffix = SUFFIX_NONE; // 与 --suffix none 同义；末次生效，与其它标量项一致
        }
        else if (wcscmp(a, L"--delete-input") == 0)
        {
            args.delete_input = true;
        }
        else if (wcscmp(a, L"--sequence") == 0)
        {
            args.sequence = true;
        }
        else if (wcscmp(a, L"--convert-only") == 0)
        {
            args.convert_only = true;
        }
        else if (wcscmp(a, L"--subsampling") == 0 && i + 1 < argc)
        {
            std::wstring s = argv[++i];
            if (s == L"444") args.jpg_subsampling = 0;
            else if (s == L"422") args.jpg_subsampling = 1;
            else if (s == L"420") args.jpg_subsampling = 2;
            else
            {
                r.errors.add("invalid_subsampling", "invalid --subsampling value (444/422/420)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
        }
        else if (wcscmp(a, L"--png-alpha") == 0 && i + 1 < argc)
        {
            std::wstring m = argv[++i];
            if (m == L"keep") args.png_keep_alpha = true;
            else if (m == L"white") args.png_keep_alpha = false;
            else
            {
                r.errors.add("invalid_png_alpha", "invalid --png-alpha value (keep/white)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
        }
        else if (wcscmp(a, L"--webp-lossless") == 0)
        {
            args.webp_lossless = true;
        }
        else if (wcscmp(a, L"--on-exist") == 0 && i + 1 < argc)
        {
            std::wstring m = argv[++i];
            if (m == L"replace") args.on_exist = ON_EXIST_REPLACE;
            else if (m == L"skip") args.on_exist = ON_EXIST_SKIP;
            else if (m == L"rename") args.on_exist = ON_EXIST_RENAME;
            else
            {
                r.errors.add("invalid_on_exist", "invalid --on-exist value (skip/replace/rename)\n");
                r.exit_code = EXIT_PARAM;
                return r;
            }
        }
        else if (wcscmp(a, L"-v") == 0)
        {
            args.verbose = true;
        }
        else if (wcscmp(a, L"-h") == 0)
        {
            r.usage_only = true;
            r.exit_code = EXIT_OK;
            return r;
        }
        else
        {
            r.errors.add("unknown_argument", "unknown or incomplete argument: %s\n", iu_to_utf8(a).c_str());
            r.print_usage = true;
            r.exit_code = EXIT_PARAM;
            return r;
        }
    }

    if (args.inputpath.empty())
    {
        r.errors.add("missing_input", "missing -i input path\n");
        r.print_usage = true;
        r.exit_code = EXIT_PARAM;
        return r;
    }

    // 尺寸模式三选一（规格：宽/高互斥，且与倍率互斥）
    {
        int modes = (args.width_given ? 1 : 0) + (args.height_given ? 1 : 0) + (args.scale_given ? 1 : 0);
        if (modes > 1)
        {
            r.errors.add("size_mode_conflict", "-s, --width and --height are mutually exclusive\n");
            r.exit_code = EXIT_PARAM;
            return r;
        }
        if ((args.width_given || args.height_given) && args.target_value <= 0)
        {
            r.errors.add("invalid_target_size", "invalid target size (must be > 0)\n");
            r.exit_code = EXIT_PARAM;
            return r;
        }
    }
    args.target_mode = args.width_given || args.height_given;
    if (args.convert_only)
        args.target_mode = false; // 转换模式不参与尺寸规划

    // ---- 参数校验（全部 -> EXIT_PARAM） ----
    // `-f same` 已在解析时置 format_same，此时 format 保持默认 jpg（不参与编码）
    if (wcscmp(args.format.c_str(), L"jpg") != 0 && wcscmp(args.format.c_str(), L"png") != 0 &&
        wcscmp(args.format.c_str(), L"webp") != 0)
    {
        r.errors.add("invalid_format", "invalid format argument (jpg/png/webp/same)\n");
        r.exit_code = EXIT_PARAM;
        return r;
    }
    if (args.convert_only && args.format_same)
    {
        r.errors.add("convert_requires_format", "--convert-only requires -f jpg/png/webp\n");
        r.exit_code = EXIT_PARAM;
        return r;
    }

    if (args.quality < 0 || args.quality > 100)
    {
        r.errors.add("invalid_quality", "invalid quality argument (0-100)\n");
        r.exit_code = EXIT_PARAM;
        return r;
    }

    if (args.tilesize_arg != 0 && args.tilesize_arg < 32)
    {
        r.errors.add("invalid_tilesize", "invalid tilesize argument (>=32 or 0=auto)\n");
        r.exit_code = EXIT_PARAM;
        return r;
    }

    r.has_args = true;
    r.exit_code = EXIT_OK;
    return r;
}

// 运行计划：执行编排只消耗这一份计划
struct RunPlan
{
    path_t inputpath;
    path_t model_id;
    path_t models_dir;
    int model_index = -1; // -1 = 转换模式 / 无模型模式（空占位清单）
    int denoise_level = 0;
    int tilesize_arg = 0;
    int gpuid_arg = -1000;
    NamingSegments naming;
    RunOptions opt;
};

struct PlanOutcome
{
    bool ok = false;
    int exit_code = EXIT_PARAM;
    ValidationErrors errors;
    RunPlan plan;
};

// 模型相关校验 + 命名段 + 运行选项（纯函数：只依赖入参与已解析的模型清单）
static PlanOutcome plan_run(const CliArgs& args, const std::vector<ModelInfo>& models)
{
    PlanOutcome r;
    // 转换模式与无模型模式（-m none）不加载模型：模型清单与参数校验整段跳过
    const bool convert_only = args.convert_only;
    const bool no_model = !convert_only && args.model_id == PATHSTR("none");
    ModelInfo convert_dummy;
    const ModelInfo* mi = &convert_dummy;
    if (!convert_only && !no_model)
    {
        const std::string wid(args.model_id.begin(), args.model_id.end());
        for (size_t i = 0; i < models.size(); i++)
        {
            if (models[i].id == wid)
            {
                r.plan.model_index = (int)i;
                break;
            }
        }
        if (r.plan.model_index < 0)
        {
            r.errors.add("unknown_model", "unknown model id: %s\n", iu_to_utf8(args.model_id).c_str());
            r.exit_code = EXIT_PARAM;
            return r;
        }
        mi = &models[(size_t)r.plan.model_index];
    }

    int denoise_level = args.denoise_level;
    if (!convert_only && !no_model && args.denoise_auto)
    {
        // AUTO 按文件估计出的档位要直接查清单，档位不连续的模型（如 realcugan-pro
        // 只有 无/高）会在运行期落到不存在的档位，故 AUTO 要求 无/低/中/高 四档齐备
        if (!denoise_auto_eligible(*mi))
        {
            r.errors.add("denoise_auto_requires_full_ladder",
                         "model %s has no full denoise ladder (AUTO requires none/low/mid/high)\n",
                         mi->id.c_str());
            r.exit_code = EXIT_PARAM;
            return r;
        }
        denoise_level = 0; // 具体档位按文件估计（见 run_files）
    }
    if (!convert_only && !no_model && mi->denoise.find(denoise_level) == mi->denoise.end())
    {
        r.errors.add("denoise_unsupported", "model %s does not support denoise level %d\n", mi->id.c_str(), denoise_level);
        r.exit_code = EXIT_PARAM;
        return r;
    }
    if (no_model && (args.denoise_auto || denoise_level != 0))
    {
        r.errors.add("no_model_requires_denoise_none", "no-model mode only supports --denoise none\n");
        r.exit_code = EXIT_PARAM;
        return r;
    }

    // ---- 命名段 ----
    std::wstring wdisplay = no_model ? L"Resize" : std::wstring(mi->display.begin(), mi->display.end());
    wchar_t scale_seg[24];
    if (args.target_mode)
    {
        swprintf(scale_seg, 24, L"%dx", args.target_value);
    }
    else
    {
        swprintf(scale_seg, 24, L"%.1fx", args.scale_arg);
    }
    // 降噪段一律写解析档位（含 n0）：无降噪（手动"无"或 AUTO 解析为 0）写 -n0，
    // 低/中/高写 -n1/2/3；直通缩放不跑模型，永不写该段
    std::wstring denoise_seg = L"-n" + std::to_wstring(denoise_level);

    NamingSegments naming;
    naming.display = wdisplay;
    naming.denoise_seg = denoise_seg;
    naming.scale_seg = scale_seg;

    // 倍率模式：倍数合法性（清单原生倍率；无模型模式任意正倍率）
    if (!convert_only && !no_model && !args.target_mode)
    {
        bool ok = false;
        for (int s : mi->scales)
        {
            if ((double)s == args.scale_arg)
            {
                ok = true;
                break;
            }
        }
        if (!ok)
        {
            r.errors.add("unsupported_scale", "unsupported scale %g for model %s (native:",
                         args.scale_arg, mi->id.c_str());
            for (int s : mi->scales)
                r.errors.add("", " %dx", s);
            r.errors.add("", ")\n");
            r.exit_code = EXIT_PARAM;
            return r;
        }
    }
    if (no_model && !args.target_mode && !(args.scale_arg > 0))
    {
        r.errors.add("invalid_scale_no_model", "invalid scale for -m none: %g\n", args.scale_arg);
        r.exit_code = EXIT_PARAM;
        return r;
    }
    const int run_scale = no_model ? 1 : (args.target_mode ? mi->scales.back() : (int)args.scale_arg);

    // 运行期标量参数：构造一律具名赋值，不依赖字段顺序
    RunOptions o;
    o.format = args.format;
    o.format_same = args.format_same;
    o.quality = args.quality;
    o.run_scale = run_scale;
    o.target_mode = args.target_mode;
    o.target_value = args.target_value;
    o.target_is_width = args.target_is_width;
    o.down_filter = args.down_filter;
    o.denoise_auto = args.denoise_auto && !convert_only;
    o.verbose = args.verbose;
    o.suffix = args.suffix;
    o.delete_input = args.delete_input;
    o.sequence = args.sequence;
    o.convert_only = convert_only;
    o.on_exist = args.on_exist;
    o.no_model = no_model;
    o.scale_arg = args.scale_arg;
    o.jpg_subsampling = args.jpg_subsampling;
    o.png_keep_alpha = args.png_keep_alpha;
    o.webp_lossless = args.webp_lossless;

    r.plan.inputpath = args.inputpath;
    r.plan.model_id = args.model_id;
    r.plan.models_dir = args.models_dir;
    r.plan.denoise_level = denoise_level;
    r.plan.tilesize_arg = args.tilesize_arg;
    r.plan.gpuid_arg = args.gpuid_arg;
    r.plan.naming = naming;
    r.plan.opt = o;
    r.ok = true;
    r.exit_code = EXIT_OK;
    return r;
}

// 参数阶段全流程（唯一触碰文件系统的一步：需要模型时读取模型清单 manifest.conf；
// 不写盘、不加载模型权重、不探测 GPU）
struct PlanPrep
{
    bool has_plan = false;
    bool usage_only = false;
    bool print_usage = false;
    int exit_code = EXIT_OK;
    ValidationErrors errors;
    RunPlan plan;
    std::vector<ModelInfo> models;
    ModelInfo dummy;

    const ModelInfo& model() const
    {
        return plan.model_index >= 0 ? models[(size_t)plan.model_index] : dummy;
    }
};

static PlanPrep prepare_plan(int argc, const wchar_t* const* argv)
{
    setlocale(LC_ALL, ""); // 与既有命令行一致：按环境 locale 解析数字

    PlanPrep r;
    const CliParse parsed = parse_cli(argc, argv);
    if (parsed.usage_only)
    {
        r.usage_only = true;
        r.exit_code = EXIT_OK;
        return r;
    }
    if (!parsed.has_args)
    {
        r.exit_code = parsed.exit_code;
        r.print_usage = parsed.print_usage;
        r.errors = parsed.errors;
        return r;
    }
    const CliArgs& args = parsed.args;
    const bool no_model = !args.convert_only && args.model_id == PATHSTR("none");
    PlanOutcome outcome;
    if (!args.convert_only && !no_model)
    {
        // ---- 模型清单 ----
        // 定位顺序：显式 --models-dir > 引擎目录/models > 引擎上级/models > CWD/models
        path_t resolved = args.models_dir;
        if (!load_models(args.models_dir, args.models_dir_given, r.models, resolved))
        {
            r.errors.add("models_manifest_unreadable",
                         "cannot read models/manifest.conf (searched CWD/models, engine-dir/models, engine-dir/../models)\n");
            r.exit_code = EXIT_PARAM;
            return r;
        }
        CliArgs resolved_args = args;
        resolved_args.models_dir = resolved;
        outcome = plan_run(resolved_args, r.models);
    }
    else
    {
        outcome = plan_run(args, r.models);
    }
    if (!outcome.ok)
    {
        r.exit_code = outcome.exit_code;
        r.errors = outcome.errors;
        return r;
    }
    r.plan = outcome.plan;
    r.has_plan = true;
    return r;
}

static void emit_plan_errors(const PlanPrep& prep)
{
    for (const std::string& line : prep.errors.lines)
        log_err("%s", line.c_str());
}

static const char* suffix_name(SuffixMode m)
{
    switch (m)
    {
    case SUFFIX_BOTH: return "both";
    case SUFFIX_FOLDER: return "folder";
    case SUFFIX_FILE: return "file";
    case SUFFIX_NONE: return "none";
    }
    return "none";
}

static const char* on_exist_name(OnExistMode m)
{
    switch (m)
    {
    case ON_EXIST_REPLACE: return "replace";
    case ON_EXIST_SKIP: return "skip";
    case ON_EXIST_RENAME: return "rename";
    }
    return "replace";
}

// 计划一行 JSON（含结尾换行）：键名与 RunOptions / CliArgs / NamingSegments 字段同名
static void emit_plan_json(const PlanPrep& prep)
{
    const RunPlan& p = prep.plan;
    const RunOptions& o = p.opt;
    const ModelInfo& mi = prep.model();
    char scale_buf[32];
    snprintf(scale_buf, sizeof(scale_buf), "%g", o.scale_arg);
    std::string s = "{\"input\":\"";
    s += json_escape(iu_to_utf8(p.inputpath));
    s += "\",\"models_dir\":\"";
    s += json_escape(iu_to_utf8(p.models_dir));
    s += "\",\"model_id\":\"";
    s += json_escape(iu_to_utf8(p.model_id));
    s += "\",\"model\":\"";
    s += json_escape(mi.id);
    s += "\",\"format\":\"";
    s += json_escape(iu_to_utf8(o.format));
    s += "\",\"format_same\":";
    s += o.format_same ? "true" : "false";
    s += ",\"quality\":";
    s += std::to_string(o.quality);
    s += ",\"run_scale\":";
    s += std::to_string(o.run_scale);
    s += ",\"scale_arg\":";
    s += scale_buf;
    s += ",\"target_mode\":";
    s += o.target_mode ? "true" : "false";
    s += ",\"target_value\":";
    s += std::to_string(o.target_value);
    s += ",\"target_is_width\":";
    s += o.target_is_width ? "true" : "false";
    s += ",\"down_filter\":\"";
    s += json_escape(iu_to_utf8(kDownFilterNames[o.down_filter]));
    s += "\",\"tilesize_arg\":";
    s += std::to_string(p.tilesize_arg);
    s += ",\"gpuid_arg\":";
    s += std::to_string(p.gpuid_arg);
    s += ",\"denoise_level\":";
    s += std::to_string(p.denoise_level);
    s += ",\"denoise_auto\":";
    s += o.denoise_auto ? "true" : "false";
    s += ",\"verbose\":";
    s += o.verbose ? "true" : "false";
    s += ",\"suffix\":\"";
    s += suffix_name(o.suffix);
    s += "\",\"delete_input\":";
    s += o.delete_input ? "true" : "false";
    s += ",\"sequence\":";
    s += o.sequence ? "true" : "false";
    s += ",\"convert_only\":";
    s += o.convert_only ? "true" : "false";
    s += ",\"on_exist\":\"";
    s += on_exist_name(o.on_exist);
    s += "\",\"no_model\":";
    s += o.no_model ? "true" : "false";
    s += ",\"jpg_subsampling\":";
    s += std::to_string(o.jpg_subsampling);
    s += ",\"png_keep_alpha\":";
    s += o.png_keep_alpha ? "true" : "false";
    s += ",\"webp_lossless\":";
    s += o.webp_lossless ? "true" : "false";
    s += ",\"display\":\"";
    s += json_escape(iu_to_utf8(p.naming.display));
    s += "\",\"denoise_seg\":\"";
    s += json_escape(iu_to_utf8(p.naming.denoise_seg));
    s += "\",\"scale_seg\":\"";
    s += json_escape(iu_to_utf8(p.naming.scale_seg));
    s += "\"}\n";
    log_out("%s", s.c_str());
}

// 引擎主体：由导出面 iu_run 包裹（异常不得逃出 DLL 边界）
static int iu_run_impl(int argc, const wchar_t* const* argv)
{
    PlanPrep prep = prepare_plan(argc, argv);
    if (prep.usage_only)
    {
        print_usage();
        return EXIT_OK;
    }
    if (!prep.has_plan)
    {
        emit_error_event(prep.errors.code.c_str(), prep.exit_code);
        emit_plan_errors(prep);
        if (prep.print_usage)
            print_usage();
        return prep.exit_code;
    }

    // ---- 执行编排：以下只消耗计划，不再解析或校验参数 ----
    const RunPlan& plan = prep.plan;
    const ModelInfo* mi = &prep.model();
    const path_t& inputpath = plan.inputpath;
    const path_t& models_dir = plan.models_dir;
    const int denoise_level = plan.denoise_level;
    const int tilesize_arg = plan.tilesize_arg;
    const int gpuid_arg = plan.gpuid_arg;
    const NamingSegments& naming = plan.naming;
    RunOptions opt = plan.opt;
    const path_t& format = opt.format;
    const bool format_same = opt.format_same;
    const SuffixMode suffix = opt.suffix;
    const bool sequence = opt.sequence;
    const bool delete_input = opt.delete_input;
    const OnExistMode on_exist = opt.on_exist;
    const bool convert_only = opt.convert_only;
    const bool target_mode = opt.target_mode;
    const bool denoise_auto = opt.denoise_auto;
    const bool verbose = opt.verbose;
    const int down_filter = opt.down_filter;
    const std::wstring& wdisplay = naming.display;
    const std::wstring& scale_seg = naming.scale_seg;

    // ---- 收集输入文件与输出路径 ----
    bool input_is_dir = path_is_directory(inputpath);
    const bool single_file = !input_is_dir;
    // 目录 + AUTO 且各文件档位不一致时，逐文件在产物名里补 -nN（工单 39）
    bool denoise_per_file = false;

    std::vector<path_t> input_files;
    std::vector<path_t> output_files;
    // AUTO 跑前探测结果（每输入一个档位，-1 = 未探测）；运行期直接复用
    std::vector<int> probed_levels;

    auto ext_is_image = [](const path_t& ext) {
        // 工单 71：复用 encoder_of_input_extension 的扩展名集合（原先这里另拄一份）——
        // 两份手写集合的后果是只改一处时 `-f same` 拿到空编码器，静默落进 WebP 分支，
        // 写出与产物后缀不符的字节
        return !encoder_of_input_extension(ext).empty();
    };

    if (input_is_dir)
    {
        std::filesystem::path in = iu_fs_path(inputpath);

        // 递归收集（工单 05）：仅顶层文件夹重命名，内部目录结构与文件名原样镜像
        std::vector<std::pair<std::filesystem::path, std::filesystem::path>> found; // (full, rel)
        for (auto& entry : std::filesystem::recursive_directory_iterator(iu_fs_path(inputpath)))
        {
            if (!entry.is_regular_file())
                continue;
            if (!ext_is_image(get_file_extension(iu_fs_path_w(entry.path().filename()))))
                continue;
            found.push_back({entry.path(), std::filesystem::relative(entry.path(), iu_fs_path(inputpath))});
        }

        // 目录遍历顺序由文件系统决定（ext4 是按名哈希、NTFS 近似创建序）：按相对路径排序，
        // 让批处理顺序与产物命名的顺序在任何平台上都确定。
        // 序列化重命名开启时，同一目录内改按资源管理器的自然序排（编号按这个顺序发）；
        // 目录之间仍按相对路径排 —— 每个目录各自从 001 起，跨目录的先后只影响处理顺序
        std::sort(found.begin(), found.end(),
                  [sequence](const std::pair<std::filesystem::path, std::filesystem::path>& a,
                             const std::pair<std::filesystem::path, std::filesystem::path>& b) {
                      if (!sequence)
                          return a.second < b.second;
                      if (a.second.parent_path() != b.second.parent_path())
                          return a.second.parent_path() < b.second.parent_path();
                      return compare_natural(iu_fs_path_w(a.second.filename()),
                                             iu_fs_path_w(b.second.filename())) < 0;
                  });

        if (found.empty())
        {
            log_err("no matching image files (jpg/jpeg/png/webp) in: %s\n", iu_to_utf8(inputpath).c_str());
            emit_error_event("no_input_images", EXIT_PARAM);
            return EXIT_PARAM;
        }

        // AUTO 的档位逐文件解析：全批一致 → 目录名写该档位、内部名不变；
        // 不一致 → 目录名写 nX、每个文件各自补 -nN（工单 39）
        // 关：目录名与产物名都不带任何段，逐文件档位只决定加载哪份权重、不进产物名，因此这一段不参与、
        // denoise_per_file 保持 false；开（文件）也要它，跑前撞车检查要用全批一致的档位段
        std::wstring dir_denoise_seg = naming.denoise_seg;
        probed_levels.assign(found.size(), -1);
        // 工单 71：AUTO 探测的格式参数用**本文件**的编码器（`-f same` 时跟随输入），
        // 与 run_files 的 alpha 口径一致（探测只影响 alpha 是否拍平，估计器只看 RGB）
        if (denoise_auto && !convert_only && suffix != SUFFIX_NONE)
        {
            auto probe_enc = [&](const path_t& p) {
                return output_format_of(p, format_same, format).enc;
            };
            const int first_level = probe_denoise_level(iu_fs_path_w(found.front().first), probe_enc(iu_fs_path_w(found.front().first)));
            probed_levels[0] = first_level;
            bool uniform = true;
            for (size_t i = 1; i < found.size() && uniform; i++)
            {
                probed_levels[i] = probe_denoise_level(iu_fs_path_w(found[i].first), probe_enc(iu_fs_path_w(found[i].first)));
                uniform = probed_levels[i] == first_level;
            }

            denoise_per_file = !uniform;
            dir_denoise_seg = denoise_per_file ? L"-nX" : (L"-n" + std::to_wstring(first_level));
        }

        // 开（两者）/开（文件夹）：产物进同级输出目录（目录名带段），目录内镜像源树的相对路径；
        // 开（文件）/关：不建输出目录，产物落**源文件同目录**，段（开（文件）才有）加在文件名上。
        // 例外：后两态与「删除输入文件」合用即整树原地转换/覆盖，二次运行会把产物当输入再跑一轮
        std::error_code ec;
        const std::filesystem::path out_dir_path = convert_only
            ? in.parent_path() / iu_fs_path(iu_fs_path_w(in.filename()) + L"-conv")
            : in.parent_path() / iu_fs_path(iu_fs_path_w(in.filename()) + L"-(" + wdisplay + L")" + dir_denoise_seg + L"-" + scale_seg);
        // 序列化重命名的编号：每个目录（相对路径的父目录）各自从 001 起，3 位补零、
        // 超过 999 自然变 4 位；产物名主干换成本编号，源文件名不动
        std::map<std::wstring, int, OrdinalLess> sequence_counter;
        for (auto& pair : found)
        {
            input_files.push_back(iu_fs_path_w(pair.first));
            path_t stem;
            if (sequence)
            {
                stem = sequence_stem(++sequence_counter[iu_fs_path_w(pair.second.parent_path())]);
            }
            else
            {
                stem = get_file_name_without_extension(iu_fs_path_w(pair.second.filename()));
            }
            if (suffix_uses_folder(suffix))
                output_files.push_back(iu_fs_path_w(out_dir_path / pair.second.parent_path() / iu_fs_path(stem)));
            else
                output_files.push_back(iu_fs_path_w(pair.first.parent_path() / iu_fs_path(stem)));
        }

        // 跑前撞车守卫（**每条命名路径都适用**）：
        //   ① 产物撞上**同批的另一个输入文件** —— 产物落源目录的那几态 + 同目录 a.png + a.jpg 配 -f jpg：
        //      a.png 的产物就是 a.jpg 本身
        //   ② 两个产物彼此同路 —— a.png + a.jpeg 配 -f jpg（两个 stem 都是 a）、
        //      a.png + a.jpg 配 -f webp（都产出 a.webp）、开后缀段的 1.jpg + 1.png 配 -f jpg
        // 不拒的后果都是静默的：某个文件从未被处理（原内容被先写出的产物盖掉），或读到上一文件刚写出的
        // 产物而被放大两轮；配 --delete-input 更会连源图一起消失（两张源图都被删、只剩一张产物）。
        // 与工单 58 的「产物覆盖自己」（同一文件）不冲突：那种情况 index 相同，两条都放行。
        // 逐文件档位（AUTO 档位不一致）时产物名在运行期才定 → 这一路跳过跑前检查，由 run_files 的
        // 运行期守卫兜住（同一个 canonical 键，产物撞输入与产物撞产物两条都判）；开（文件）在目标尺寸
        // 模式下逐文件才知走 SR 还是直通缩放（产物名分别是 -(模型名)-… 与 -(Resize)-…），跑前同样算不准。
        // 门控与运行期守卫同一判据（collision_guard_enabled）：「序列化重命名」与「删除输入文件」
        // 都关时才生效；任一打开即用户主动进入命名/清理模式，产物一律覆盖、不报错
        const bool collision_guard = collision_guard_enabled(sequence, delete_input, on_exist);
        const bool name_unknown_before_run = denoise_per_file || (suffix == SUFFIX_FILE && target_mode);
        if (collision_guard && !name_unknown_before_run)
        {
            std::map<std::wstring, size_t, OrdinalLess> by_input;
            for (size_t i = 0; i < input_files.size(); i++)
                by_input[canonical_path_key(input_files[i])] = i;
            std::map<std::wstring, size_t, OrdinalLess> by_product;
            for (size_t i = 0; i < output_files.size(); i++)
            {
                const OutputFormat fmt = output_format_of(input_files[i], format_same, format);
                const int lvl = probed_levels[i] >= 0 ? probed_levels[i] : denoise_level;
                const FilePlan plan = build_file_plan(output_files[i], 0, 0, lvl, fmt, naming, opt, false,
                                                      denoise_per_file);
                const std::wstring key = canonical_path_key(plan.outpath);
                const ProductCollision collision = check_product_collision(key, i, by_input, by_product);
                if (collision == ProductCollision::AnotherInput)
                {
                    const size_t other = by_input.find(key)->second;
                    log_err("output of %s would overwrite another input file: %s\n",
                            iu_to_utf8(input_files[i]).c_str(), iu_to_utf8(input_files[other]).c_str());
                    log_err("(with --suffix none/file the output keeps the original name, so same-name files of\n"
                            " different extensions in one directory collide; use --suffix both/folder or split them)\n");
                    emit_error_event("output_would_overwrite_input", EXIT_PARAM);
                    return EXIT_PARAM;
                }
                if (collision == ProductCollision::AlreadyWritten)
                {
                    const size_t other = by_product.find(key)->second;
                    log_err("outputs of %s and %s are the same file: %s\n",
                            iu_to_utf8(input_files[i]).c_str(), iu_to_utf8(input_files[other]).c_str(),
                            iu_to_utf8(plan.outpath).c_str());
                    log_err("(two inputs with the same name but different extensions write to one output;\n"
                            " use \"-f same\" to keep each input's own format, or split them)\n");
                    emit_error_event("outputs_collide", EXIT_PARAM);
                    return EXIT_PARAM;
                }
                by_product[key] = i;
            }
        }

        if (suffix_uses_folder(suffix))
        {
            std::filesystem::create_directories(out_dir_path, ec);
            if (ec)
            {
                log_err("cannot create output directory: %s (%s)\n", iu_to_utf8(iu_fs_path_w(out_dir_path)).c_str(), ec.message().c_str());
                emit_error_event("output_dir_create_failed", EXIT_IO);
                return EXIT_IO;
            }
            for (auto& pair : found)
                std::filesystem::create_directories(out_dir_path / pair.second.parent_path(), ec);
        }
    }
    else
    {
        if (!ext_is_image(get_file_extension(inputpath)))
        {
            log_err("unsupported input file type: %s (jpg/jpeg/png/webp)\n", iu_to_utf8(inputpath).c_str());
            emit_error_event("input_type_unsupported", EXIT_PARAM);
            return EXIT_PARAM;
        }
        if (!filepath_is_readable(inputpath))
        {
            log_err("input file not readable: %s\n", iu_to_utf8(inputpath).c_str());
            emit_error_event("input_not_readable", EXIT_IO);
            return EXIT_IO;
        }
        input_files.push_back(inputpath);
        // 单文件输出路径在 run_files 内按实际路径（SR / 直通缩放）生成
    }

    // 只转换不超分：不加载模型、不初始化推理，直接复用文件任务循环
    if (convert_only)
    {
        return run_files<Waifu2xEngine>(nullptr, models_dir, *mi, input_files, output_files, single_file,
                                        false, 0, probed_levels, naming, opt);
    }

    // ---- ncnn 初始化 ----
    ncnn::create_gpu_instance();

    int gpuid = gpuid_arg;
    if (gpuid == -1000)
    {
        gpuid = ncnn::get_default_gpu_index();
    }

    int gpu_count = ncnn::get_gpu_count();
    if (gpuid != -1 && (gpuid < 0 || gpuid >= gpu_count))
    {
        log_err("invalid gpu device (available: %d)\n", gpu_count);
        emit_error_event("invalid_gpu_device", EXIT_PARAM);
        ncnn::destroy_gpu_instance();
        return EXIT_PARAM;
    }

    if (gpuid != -1 && gpu_count == 0)
    {
        log_err("warning: no Vulkan device found, falling back to CPU\n");
        gpuid = -1;
    }

    // tile 自动策略（按显存堆预算分档，镜像各官方引擎）
    int tilesize = tilesize_arg;
    if (tilesize == 0)
    {
        if (gpuid == -1)
        {
            tilesize = 400;
        }
        else
        {
            uint32_t heap_budget = ncnn::get_gpu_device(gpuid)->get_heap_budget();
            if (mi->tileauto == "cunet")
            {
                if (heap_budget > 2600)
                    tilesize = 400;
                else if (heap_budget > 740)
                    tilesize = 200;
                else if (heap_budget > 250)
                    tilesize = 100;
                else
                    tilesize = 32;
            }
            else if (mi->tileauto == "realesrgan")
            {
                if (heap_budget > 1900)
                    tilesize = 200;
                else if (heap_budget > 550)
                    tilesize = 100;
                else if (heap_budget > 190)
                    tilesize = 64;
                else
                    tilesize = 32;
            }
            else // upconv | cugan
            {
                if (heap_budget > 1900)
                    tilesize = 400;
                else if (heap_budget > 550)
                    tilesize = 200;
                else if (heap_budget > 190)
                    tilesize = 100;
                else
                    tilesize = 32;
            }
        }
    }

    int cpu_count = std::max(1, ncnn::get_cpu_count());
    int num_threads = gpuid == -1 ? std::min(4, cpu_count) : 1;

    if (verbose)
    {
        log_err("model: %s arch=%s denoise=%d tilesize=%d gpuid=%d mode=%s\n",
                mi->id.c_str(), mi->arch.c_str(), denoise_level, tilesize, gpuid,
                target_mode ? "target" : "ratio");
        log_err("down-filter: %s\n", iu_to_utf8(kDownFilterNames[down_filter]).c_str());
    }

    // ---- 按架构创建引擎并执行循环 ----
    int rc = EXIT_OK;

    opt.tilesize = tilesize;
    auto run_arch = [&](auto* engine) {
        return run_files(engine, models_dir, *mi, input_files, output_files, single_file, denoise_per_file,
                         denoise_level, probed_levels, naming, opt);
    };

    if (mi->arch == "waifu2x")
    {
        Waifu2xEngine engine(gpuid, num_threads);
        rc = run_arch(&engine);
    }
    else if (mi->arch == "cugan")
    {
        CuganEngine engine(gpuid, num_threads, mi->pro);
        rc = run_arch(&engine);
    }
    else // rrdb | compact
    {
        RealesrganEngine engine(gpuid, num_threads);
        rc = run_arch(&engine);
    }

    ncnn::destroy_gpu_instance();
    return rc;
}

IU_API void iu_request_cancel(void)
{
    g_cancel_requested.store(true, std::memory_order_relaxed);
}

// 任务执行面公共实现：事件回调为空即命令行行协议模式；非空即事件模式
static int run_with_callbacks(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb,
                              iu_event_cb event_cb, void* user)
{
    g_cancel_requested.store(false, std::memory_order_relaxed);
    g_out_cb = out_cb;
    g_err_cb = err_cb;
    g_user = user;
    g_event_cb = event_cb;
    // 模型实现（waifu2x / realcugan / realesrgan）的输出也走宿主回调，不再直写 stderr；
    // 每次调用都重设，避免悬空回调
    iu_set_log_sink(g_err_cb, g_user);

    // 异常不得逃出导出面：std::filesystem 在权限拒绝 / 内存不足时会抛异常，
    // 逃出 DLL 边界即 std::terminate，会把宿主 GUI 一起带走
    try
    {
        return iu_run_impl(argc, argv);
    }
    catch (const std::filesystem::filesystem_error& e)
    {
        log_err("filesystem error: %s\n", e.what());
        emit_error_event("filesystem_error", EXIT_IO);
        return EXIT_IO;
    }
    catch (const std::exception& e)
    {
        log_err("internal error: %s\n", e.what());
        emit_error_event("internal_error", EXIT_INFER);
        return EXIT_INFER;
    }
    catch (...)
    {
        log_err("internal error: unknown exception\n");
        emit_error_event("internal_error", EXIT_INFER);
        return EXIT_INFER;
    }
}

IU_API int iu_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb, void* user)
{
    return run_with_callbacks(argc, argv, out_cb, err_cb, 0, user);
}

IU_API int iu_run_events(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb,
                         iu_event_cb event_cb, void* user)
{
    return run_with_callbacks(argc, argv, out_cb, err_cb, event_cb, user);
}

// 只读计划查询面：与 iu_run 共用同一份解析、校验与计划（见 prepare_plan），
// 不进入执行编排；异常不得逃出 DLL 边界。
IU_API int iu_plan_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb,
                       iu_event_cb event_cb, void* user)
{
    g_out_cb = out_cb;
    g_err_cb = err_cb;
    g_user = user;
    g_event_cb = event_cb;
    try
    {
        const PlanPrep prep = prepare_plan(argc, argv);
        if (prep.usage_only)
        {
            print_usage();
            return EXIT_OK;
        }
        if (!prep.has_plan)
        {
            emit_error_event(prep.errors.code.c_str(), prep.exit_code);
            emit_plan_errors(prep);
            if (prep.print_usage)
                print_usage();
            return prep.exit_code;
        }
        emit_plan_json(prep);
        return EXIT_OK;
    }
    catch (...)
    {
        emit_error_event("internal_error", EXIT_PARAM);
        return EXIT_PARAM;
    }
}

// 只读模型查询面：成功返回 0，每个模型一行 UTF-8 JSON 交 out_cb；清单不可读或为空返回 1。
// 异常不得逃出 DLL 边界。
IU_API int iu_list_models(const wchar_t* models_dir, iu_line_cb out_cb, void* user)
{
    try
    {
        path_t resolved;
        std::vector<ModelInfo> models;
        const bool given = models_dir && models_dir[0] != L'\0';
        if (!load_models(given ? path_t(models_dir) : path_t(), given, models, resolved))
            return EXIT_PARAM;
        for (const ModelInfo& mi : models)
            emit_model_json(mi, out_cb, user);
        return EXIT_OK;
    }
    catch (...)
    {
        return EXIT_PARAM;
    }
}
