// 模型后端共用的推理骨架：分块 / TTA / 预处理与后处理调度。
// 各后端只保留权重加载、单次前向（GPU/CPU）以及各自的 shader 管线与归一化差异。

#ifndef MODEL_SKELETON_H
#define MODEL_SKELETON_H

#include <algorithm>
#include <cstring>
#include <functional>
#include <string>
#include <vector>

// ncnn
#include "net.h"
#include "gpu.h"
#include "layer.h"

namespace iu {

// 模型后端共用配置字段（IEngine::configure 填充）
struct BackendConfig
{
    int noise = 0;
    int scale = 2;
    int tilesize = 200;
    int prepadding = 32;
    int syncgap = 0;
    bool pro = false;
};

// 预填充取整规则（各后端 / GPU 与 CPU 路径不同）
enum class PrepadRule
{
    None,
    Waifu2x,    // scale 1 -> 4 对齐；scale 2 -> 2 对齐
    Realcugan,  // scale 1/3 -> 4 对齐；scale 2/4 -> 2 对齐
    ScaleRound, // scale != 1 时对齐到 scale 的倍数（RealESRGAN CPU 路径）
};

inline int skeleton_prepad_extra(PrepadRule rule, int scale, int nopad)
{
    if (rule == PrepadRule::Waifu2x)
    {
        if (scale == 1)
            return (nopad + 3) / 4 * 4 - nopad;
        if (scale == 2)
            return (nopad + 1) / 2 * 2 - nopad;
    }
    else if (rule == PrepadRule::Realcugan)
    {
        if (scale == 1 || scale == 3)
            return (nopad + 3) / 4 * 4 - nopad;
        if (scale == 2 || scale == 4)
            return (nopad + 1) / 2 * 2 - nopad;
    }
    else if (rule == PrepadRule::ScaleRound)
    {
        if (scale != 1)
            return (nopad + (scale - 1)) / scale * scale - nopad;
    }
    return 0;
}

// 后处理 shader 的常量布局（各后端 shader 参数不同）
enum class PostprocLayout
{
    Standard,
    Realesrgan,
    Realcugan4x,
};

// 浮点归一化模式（pro 权重走 [0.15, 0.85] 仿射）
enum class NormMode
{
    MulInv255,
    ProAffine,
};

// CPU 输入归一化方式：ByteReinterpret 把 float 缓冲按原始字节读取后除以 255
enum class CpuNormMode
{
    Float,
    ByteReinterpret,
};

inline float skeleton_norm(NormMode mode, float v)
{
    if (mode == NormMode::ProAffine)
        return v * (0.7f / 255.f) + 0.15f;
    return v * (1 / 255.f);
}

inline float skeleton_denorm(bool pro, float v)
{
    return pro ? (v - 0.15f) * (255.f / 0.7f) : v * 255.f;
}

// ---- 分块 / TTA 遍历骨架 ----

// 按 tile_size 切分图像，按 tile_step 步进遍历完整块组。
// fn(yi, xi, xtiles, ytiles)；返回遍历的块组数。
template <typename Fn>
int skeleton_tile_grid(int w, int h, int tile_size, int tile_step, Fn fn)
{
    const int xtiles = (w + tile_size - 1) / tile_size;
    const int ytiles = (h + tile_size - 1) / tile_size;

    int blocks = 0;
    for (int yi = 0; yi + tile_step - 1 < ytiles; yi += tile_step)
    {
        for (int xi = 0; xi + tile_step - 1 < xtiles; xi += tile_step)
        {
            fn(yi, xi, xtiles, ytiles);
            blocks++;
        }
    }
    return blocks;
}

// 遍历 TTA 方向：开启 TTA 时为 0..7，否则仅 0。
template <typename Fn>
void skeleton_for_tta(bool tta_mode, Fn fn)
{
    const int directions = tta_mode ? 8 : 1;
    for (int ti = 0; ti < directions; ti++)
    {
        fn(ti);
    }
}

// ---- GPU 骨架 ----

inline void skeleton_gpu_alpha(
    int scale,
    ncnn::Layer* bicubic_2x,
    ncnn::Layer* bicubic_3x,
    ncnn::Layer* bicubic_4x,
    const ncnn::VkMat& in_alpha_tile_gpu,
    ncnn::VkMat& out_alpha_tile_gpu,
    ncnn::VkCompute& cmd,
    const ncnn::Option& opt)
{
    if (scale == 1)
    {
        out_alpha_tile_gpu = in_alpha_tile_gpu;
    }
    if (scale == 2)
    {
        bicubic_2x->forward(in_alpha_tile_gpu, out_alpha_tile_gpu, cmd, opt);
    }
    if (scale == 3)
    {
        bicubic_3x->forward(in_alpha_tile_gpu, out_alpha_tile_gpu, cmd, opt);
    }
    if (scale == 4)
    {
        bicubic_4x->forward(in_alpha_tile_gpu, out_alpha_tile_gpu, cmd, opt);
    }
}

inline void skeleton_gpu_postproc_tta(
    ncnn::Pipeline* postproc,
    PostprocLayout layout,
    ncnn::VkCompute& cmd,
    const ncnn::VkMat& in_gpu,
    ncnn::VkMat out_tile_gpu[8],
    const ncnn::VkMat& out_alpha_tile_gpu,
    ncnn::VkMat& out_gpu,
    int xi,
    int yi,
    int TILE_SIZE_X,
    int TILE_SIZE_Y,
    int scale,
    int prepadding,
    int channels)
{
    if (layout == PostprocLayout::Realcugan4x)
    {
        std::vector<ncnn::VkMat> bindings(11);
        bindings[0] = in_gpu;
        bindings[1] = out_tile_gpu[0];
        bindings[2] = out_tile_gpu[1];
        bindings[3] = out_tile_gpu[2];
        bindings[4] = out_tile_gpu[3];
        bindings[5] = out_tile_gpu[4];
        bindings[6] = out_tile_gpu[5];
        bindings[7] = out_tile_gpu[6];
        bindings[8] = out_tile_gpu[7];
        bindings[9] = out_alpha_tile_gpu;
        bindings[10] = out_gpu;

        std::vector<ncnn::vk_constant_type> constants(16);
        constants[0].i = in_gpu.w;
        constants[1].i = in_gpu.h;
        constants[2].i = in_gpu.cstep;
        constants[3].i = out_tile_gpu[0].w;
        constants[4].i = out_tile_gpu[0].h;
        constants[5].i = out_tile_gpu[0].cstep;
        constants[6].i = out_gpu.w;
        constants[7].i = out_gpu.h;
        constants[8].i = out_gpu.cstep;
        constants[9].i = xi * TILE_SIZE_X;
        constants[10].i = std::min(yi * TILE_SIZE_Y, prepadding);
        constants[11].i = xi * TILE_SIZE_X * scale;
        constants[12].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        constants[13].i = channels;
        constants[14].i = out_alpha_tile_gpu.w;
        constants[15].i = out_alpha_tile_gpu.h;

        ncnn::VkMat dispatcher;
        dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        dispatcher.h = out_gpu.h;
        dispatcher.c = channels;

        cmd.record_pipeline(postproc, bindings, constants, dispatcher);
        return;
    }

    std::vector<ncnn::VkMat> bindings(10);
    bindings[0] = out_tile_gpu[0];
    bindings[1] = out_tile_gpu[1];
    bindings[2] = out_tile_gpu[2];
    bindings[3] = out_tile_gpu[3];
    bindings[4] = out_tile_gpu[4];
    bindings[5] = out_tile_gpu[5];
    bindings[6] = out_tile_gpu[6];
    bindings[7] = out_tile_gpu[7];
    bindings[8] = out_alpha_tile_gpu;
    bindings[9] = out_gpu;

    if (layout == PostprocLayout::Realesrgan)
    {
        std::vector<ncnn::vk_constant_type> constants(13);
        constants[0].i = out_tile_gpu[0].w;
        constants[1].i = out_tile_gpu[0].h;
        constants[2].i = out_tile_gpu[0].cstep;
        constants[3].i = out_gpu.w;
        constants[4].i = out_gpu.h;
        constants[5].i = out_gpu.cstep;
        constants[6].i = xi * TILE_SIZE_X * scale;
        constants[7].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        constants[8].i = prepadding * scale;
        constants[9].i = prepadding * scale;
        constants[10].i = channels;
        constants[11].i = out_alpha_tile_gpu.w;
        constants[12].i = out_alpha_tile_gpu.h;

        ncnn::VkMat dispatcher;
        dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        dispatcher.h = out_gpu.h;
        dispatcher.c = channels;

        cmd.record_pipeline(postproc, bindings, constants, dispatcher);
        return;
    }

    std::vector<ncnn::vk_constant_type> constants(11);
    constants[0].i = out_tile_gpu[0].w;
    constants[1].i = out_tile_gpu[0].h;
    constants[2].i = out_tile_gpu[0].cstep;
    constants[3].i = out_gpu.w;
    constants[4].i = out_gpu.h;
    constants[5].i = out_gpu.cstep;
    constants[6].i = xi * TILE_SIZE_X * scale;
    constants[7].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
    constants[8].i = channels;
    constants[9].i = out_alpha_tile_gpu.w;
    constants[10].i = out_alpha_tile_gpu.h;

    ncnn::VkMat dispatcher;
    dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
    dispatcher.h = out_gpu.h;
    dispatcher.c = channels;

    cmd.record_pipeline(postproc, bindings, constants, dispatcher);
}

inline void skeleton_gpu_postproc_single(
    ncnn::Pipeline* postproc,
    PostprocLayout layout,
    ncnn::VkCompute& cmd,
    const ncnn::VkMat& in_gpu,
    const ncnn::VkMat& out_tile_gpu,
    const ncnn::VkMat& out_alpha_tile_gpu,
    ncnn::VkMat& out_gpu,
    int xi,
    int yi,
    int TILE_SIZE_X,
    int TILE_SIZE_Y,
    int scale,
    int prepadding,
    int channels)
{
    if (layout == PostprocLayout::Realcugan4x)
    {
        std::vector<ncnn::VkMat> bindings(4);
        bindings[0] = in_gpu;
        bindings[1] = out_tile_gpu;
        bindings[2] = out_alpha_tile_gpu;
        bindings[3] = out_gpu;

        std::vector<ncnn::vk_constant_type> constants(16);
        constants[0].i = in_gpu.w;
        constants[1].i = in_gpu.h;
        constants[2].i = in_gpu.cstep;
        constants[3].i = out_tile_gpu.w;
        constants[4].i = out_tile_gpu.h;
        constants[5].i = out_tile_gpu.cstep;
        constants[6].i = out_gpu.w;
        constants[7].i = out_gpu.h;
        constants[8].i = out_gpu.cstep;
        constants[9].i = xi * TILE_SIZE_X;
        constants[10].i = std::min(yi * TILE_SIZE_Y, prepadding);
        constants[11].i = xi * TILE_SIZE_X * scale;
        constants[12].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        constants[13].i = channels;
        constants[14].i = out_alpha_tile_gpu.w;
        constants[15].i = out_alpha_tile_gpu.h;

        ncnn::VkMat dispatcher;
        dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        dispatcher.h = out_gpu.h;
        dispatcher.c = channels;

        cmd.record_pipeline(postproc, bindings, constants, dispatcher);
        return;
    }

    std::vector<ncnn::VkMat> bindings(3);
    bindings[0] = out_tile_gpu;
    bindings[1] = out_alpha_tile_gpu;
    bindings[2] = out_gpu;

    if (layout == PostprocLayout::Realesrgan)
    {
        std::vector<ncnn::vk_constant_type> constants(13);
        constants[0].i = out_tile_gpu.w;
        constants[1].i = out_tile_gpu.h;
        constants[2].i = out_tile_gpu.cstep;
        constants[3].i = out_gpu.w;
        constants[4].i = out_gpu.h;
        constants[5].i = out_gpu.cstep;
        constants[6].i = xi * TILE_SIZE_X * scale;
        constants[7].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        constants[8].i = prepadding * scale;
        constants[9].i = prepadding * scale;
        constants[10].i = channels;
        constants[11].i = out_alpha_tile_gpu.w;
        constants[12].i = out_alpha_tile_gpu.h;

        ncnn::VkMat dispatcher;
        dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
        dispatcher.h = out_gpu.h;
        dispatcher.c = channels;

        cmd.record_pipeline(postproc, bindings, constants, dispatcher);
        return;
    }

    std::vector<ncnn::vk_constant_type> constants(11);
    constants[0].i = out_tile_gpu.w;
    constants[1].i = out_tile_gpu.h;
    constants[2].i = out_tile_gpu.cstep;
    constants[3].i = out_gpu.w;
    constants[4].i = out_gpu.h;
    constants[5].i = out_gpu.cstep;
    constants[6].i = xi * TILE_SIZE_X * scale;
    constants[7].i = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
    constants[8].i = channels;
    constants[9].i = out_alpha_tile_gpu.w;
    constants[10].i = out_alpha_tile_gpu.h;

    ncnn::VkMat dispatcher;
    dispatcher.w = std::min(TILE_SIZE_X * scale, out_gpu.w - xi * TILE_SIZE_X * scale);
    dispatcher.h = out_gpu.h;
    dispatcher.c = channels;

    cmd.record_pipeline(postproc, bindings, constants, dispatcher);
}

// GPU 单次前向钩子：对单个图块（TTA 时为某个方向）执行一次模型前向。
// ti 为 TTA 方向序号（非 TTA 为 0）。
template <typename Forward>
int skeleton_gpu(
    const ncnn::VulkanDevice* vkdev,
    const ncnn::Net& net,
    const BackendConfig& cfg,
    bool tta_mode,
    PrepadRule prepad_rule,
    ncnn::Pipeline* preproc,
    ncnn::Pipeline* postproc,
    PostprocLayout postproc_layout,
    ncnn::Layer* bicubic_2x,
    ncnn::Layer* bicubic_3x,
    ncnn::Layer* bicubic_4x,
    int tile_size,
    int tile_step,
    bool write_output,
    const ncnn::Option& opt,
    const ncnn::Mat& inimage,
    ncnn::Mat& outimage,
    Forward forward)
{
    const unsigned char* pixeldata = (const unsigned char*)inimage.data;
    const int w = inimage.w;
    const int h = inimage.h;
    const int channels = inimage.elempack;
    const int scale = cfg.scale;
    const int prepadding = cfg.prepadding;

    const int TILE_SIZE_X = tile_size;
    const int TILE_SIZE_Y = tile_size;

    // each tile
    const int xtiles = (w + TILE_SIZE_X - 1) / TILE_SIZE_X;
    const int ytiles = (h + TILE_SIZE_Y - 1) / TILE_SIZE_Y;

    const bool int8_direct = (opt.use_fp16_storage || opt.use_fp16_packed) && opt.use_int8_storage;
    const size_t in_out_tile_elemsize = (opt.use_fp16_storage || opt.use_fp16_packed) ? 2u : 4u;

    for (int yi = 0; yi + tile_step - 1 < ytiles; yi += tile_step)
    {
        const int tile_h_nopad = std::min((yi + 1) * TILE_SIZE_Y, h) - yi * TILE_SIZE_Y;

        int prepadding_bottom = prepadding + skeleton_prepad_extra(prepad_rule, scale, tile_h_nopad);

        int in_tile_y0 = std::max(yi * TILE_SIZE_Y - prepadding, 0);
        int in_tile_y1 = std::min((yi + 1) * TILE_SIZE_Y + prepadding_bottom, h);

        ncnn::Mat in;
        if (int8_direct)
        {
            in = ncnn::Mat(w, (in_tile_y1 - in_tile_y0), (unsigned char*)pixeldata + (size_t)in_tile_y0 * w * channels, (size_t)channels, 1);
        }
        else
        {
            if (channels == 3)
            {
                in = ncnn::Mat::from_pixels(pixeldata + (size_t)in_tile_y0 * w * channels, ncnn::Mat::PIXEL_RGB, w, (in_tile_y1 - in_tile_y0));
            }
            if (channels == 4)
            {
                in = ncnn::Mat::from_pixels(pixeldata + (size_t)in_tile_y0 * w * channels, ncnn::Mat::PIXEL_RGBA, w, (in_tile_y1 - in_tile_y0));
            }
        }

        ncnn::VkCompute cmd(vkdev);

        // upload
        ncnn::VkMat in_gpu;
        {
            cmd.record_clone(in, in_gpu, opt);

            if (xtiles > 1)
            {
                cmd.submit_and_wait();
                cmd.reset();
            }
        }

        int out_tile_y0 = std::max(yi * TILE_SIZE_Y, 0);
        int out_tile_y1 = std::min((yi + 1) * TILE_SIZE_Y, h);

        ncnn::VkMat out_gpu;
        if (write_output)
        {
            if (int8_direct)
            {
                out_gpu.create(w * scale, (out_tile_y1 - out_tile_y0) * scale, (size_t)channels, 1, opt.blob_vkallocator);
            }
            else
            {
                out_gpu.create(w * scale, (out_tile_y1 - out_tile_y0) * scale, channels, (size_t)4u, 1, opt.blob_vkallocator);
            }
        }

        for (int xi = 0; xi + tile_step - 1 < xtiles; xi += tile_step)
        {
            const int tile_w_nopad = std::min((xi + 1) * TILE_SIZE_X, w) - xi * TILE_SIZE_X;

            int prepadding_right = prepadding + skeleton_prepad_extra(prepad_rule, scale, tile_w_nopad);

            if (tta_mode)
            {
                // preproc
                ncnn::VkMat in_tile_gpu[8];
                ncnn::VkMat in_alpha_tile_gpu;
                {
                    // crop tile
                    int tile_x0 = xi * TILE_SIZE_X - prepadding;
                    int tile_x1 = std::min((xi + 1) * TILE_SIZE_X, w) + prepadding_right;
                    int tile_y0 = yi * TILE_SIZE_Y - prepadding;
                    int tile_y1 = std::min((yi + 1) * TILE_SIZE_Y, h) + prepadding_bottom;

                    in_tile_gpu[0].create(tile_x1 - tile_x0, tile_y1 - tile_y0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[1].create(tile_x1 - tile_x0, tile_y1 - tile_y0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[2].create(tile_x1 - tile_x0, tile_y1 - tile_y0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[3].create(tile_x1 - tile_x0, tile_y1 - tile_y0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[4].create(tile_y1 - tile_y0, tile_x1 - tile_x0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[5].create(tile_y1 - tile_y0, tile_x1 - tile_x0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[6].create(tile_y1 - tile_y0, tile_x1 - tile_x0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    in_tile_gpu[7].create(tile_y1 - tile_y0, tile_x1 - tile_x0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);

                    if (channels == 4)
                    {
                        in_alpha_tile_gpu.create(tile_w_nopad, tile_h_nopad, 1, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    }

                    std::vector<ncnn::VkMat> bindings(10);
                    bindings[0] = in_gpu;
                    bindings[1] = in_tile_gpu[0];
                    bindings[2] = in_tile_gpu[1];
                    bindings[3] = in_tile_gpu[2];
                    bindings[4] = in_tile_gpu[3];
                    bindings[5] = in_tile_gpu[4];
                    bindings[6] = in_tile_gpu[5];
                    bindings[7] = in_tile_gpu[6];
                    bindings[8] = in_tile_gpu[7];
                    bindings[9] = in_alpha_tile_gpu;

                    std::vector<ncnn::vk_constant_type> constants(13);
                    constants[0].i = in_gpu.w;
                    constants[1].i = in_gpu.h;
                    constants[2].i = in_gpu.cstep;
                    constants[3].i = in_tile_gpu[0].w;
                    constants[4].i = in_tile_gpu[0].h;
                    constants[5].i = in_tile_gpu[0].cstep;
                    constants[6].i = prepadding;
                    constants[7].i = prepadding;
                    constants[8].i = xi * TILE_SIZE_X;
                    constants[9].i = std::min(yi * TILE_SIZE_Y, prepadding);
                    constants[10].i = channels;
                    constants[11].i = in_alpha_tile_gpu.w;
                    constants[12].i = in_alpha_tile_gpu.h;

                    ncnn::VkMat dispatcher;
                    dispatcher.w = in_tile_gpu[0].w;
                    dispatcher.h = in_tile_gpu[0].h;
                    dispatcher.c = channels;

                    cmd.record_pipeline(preproc, bindings, constants, dispatcher);
                }

                // forward（8 个 TTA 方向）
                ncnn::VkMat out_tile_gpu[8];
                for (int ti = 0; ti < 8; ti++)
                {
                    forward(in_tile_gpu[ti], out_tile_gpu[ti], cmd, opt, opt.blob_vkallocator, opt.staging_vkallocator, ti, yi, xi);
                }

                ncnn::VkMat out_alpha_tile_gpu;
                if (write_output && channels == 4)
                {
                    skeleton_gpu_alpha(scale, bicubic_2x, bicubic_3x, bicubic_4x, in_alpha_tile_gpu, out_alpha_tile_gpu, cmd, opt);
                }

                if (write_output)
                {
                    skeleton_gpu_postproc_tta(postproc, postproc_layout, cmd, in_gpu, out_tile_gpu, out_alpha_tile_gpu, out_gpu,
                                              xi, yi, TILE_SIZE_X, TILE_SIZE_Y, scale, prepadding, channels);
                }
            }
            else
            {
                // preproc
                ncnn::VkMat in_tile_gpu;
                ncnn::VkMat in_alpha_tile_gpu;
                {
                    // crop tile
                    int tile_x0 = xi * TILE_SIZE_X - prepadding;
                    int tile_x1 = std::min((xi + 1) * TILE_SIZE_X, w) + prepadding_right;
                    int tile_y0 = yi * TILE_SIZE_Y - prepadding;
                    int tile_y1 = std::min((yi + 1) * TILE_SIZE_Y, h) + prepadding_bottom;

                    in_tile_gpu.create(tile_x1 - tile_x0, tile_y1 - tile_y0, 3, in_out_tile_elemsize, 1, opt.blob_vkallocator);

                    if (channels == 4)
                    {
                        in_alpha_tile_gpu.create(tile_w_nopad, tile_h_nopad, 1, in_out_tile_elemsize, 1, opt.blob_vkallocator);
                    }

                    std::vector<ncnn::VkMat> bindings(3);
                    bindings[0] = in_gpu;
                    bindings[1] = in_tile_gpu;
                    bindings[2] = in_alpha_tile_gpu;

                    std::vector<ncnn::vk_constant_type> constants(13);
                    constants[0].i = in_gpu.w;
                    constants[1].i = in_gpu.h;
                    constants[2].i = in_gpu.cstep;
                    constants[3].i = in_tile_gpu.w;
                    constants[4].i = in_tile_gpu.h;
                    constants[5].i = in_tile_gpu.cstep;
                    constants[6].i = prepadding;
                    constants[7].i = prepadding;
                    constants[8].i = xi * TILE_SIZE_X;
                    constants[9].i = std::min(yi * TILE_SIZE_Y, prepadding);
                    constants[10].i = channels;
                    constants[11].i = in_alpha_tile_gpu.w;
                    constants[12].i = in_alpha_tile_gpu.h;

                    ncnn::VkMat dispatcher;
                    dispatcher.w = in_tile_gpu.w;
                    dispatcher.h = in_tile_gpu.h;
                    dispatcher.c = channels;

                    cmd.record_pipeline(preproc, bindings, constants, dispatcher);
                }

                // forward
                ncnn::VkMat out_tile_gpu;
                forward(in_tile_gpu, out_tile_gpu, cmd, opt, opt.blob_vkallocator, opt.staging_vkallocator, 0, yi, xi);

                ncnn::VkMat out_alpha_tile_gpu;
                if (write_output && channels == 4)
                {
                    skeleton_gpu_alpha(scale, bicubic_2x, bicubic_3x, bicubic_4x, in_alpha_tile_gpu, out_alpha_tile_gpu, cmd, opt);
                }

                if (write_output)
                {
                    skeleton_gpu_postproc_single(postproc, postproc_layout, cmd, in_gpu, out_tile_gpu, out_alpha_tile_gpu, out_gpu,
                                                 xi, yi, TILE_SIZE_X, TILE_SIZE_Y, scale, prepadding, channels);
                }
            }

            if (xtiles > 1)
            {
                cmd.submit_and_wait();
                cmd.reset();
            }
        }

        // 无输出阶段（如 SE stage0）：提交本行累积的前向命令
        if (!write_output)
        {
            cmd.submit_and_wait();
            cmd.reset();
        }

        // download
        if (write_output)
        {
            ncnn::Mat out;

            if (int8_direct)
            {
                out = ncnn::Mat(out_gpu.w, out_gpu.h, (unsigned char*)outimage.data + (size_t)yi * scale * TILE_SIZE_Y * w * scale * channels, (size_t)channels, 1, opt.blob_allocator);
            }

            cmd.record_clone(out_gpu, out, opt);

            cmd.submit_and_wait();

            if (!int8_direct)
            {
                if (channels == 3)
                {
                    out.to_pixels((unsigned char*)outimage.data + (size_t)yi * scale * TILE_SIZE_Y * w * scale * channels, ncnn::Mat::PIXEL_RGB);
                }
                if (channels == 4)
                {
                    out.to_pixels((unsigned char*)outimage.data + (size_t)yi * scale * TILE_SIZE_Y * w * scale * channels, ncnn::Mat::PIXEL_RGBA);
                }
            }
        }
    }

    return 0;
}

// ---- CPU 骨架 ----

struct CpuTileContext
{
    const ncnn::Mat* in_tile; // 预处理并填充后的输入（TTA 时为方向 0）
    int w;
    int h;
    int channels;
    int xi;
    int yi;
    int tile_w_nopad;
    int tile_h_nopad;
    int pad_left;
    int pad_top;
    int tile_size;
    int scale;
};

struct CpuSkeletonConfig
{
    const BackendConfig* cfg = nullptr;
    const ncnn::Net* net = nullptr;
    bool tta_mode = false;
    PrepadRule prepad_rule = PrepadRule::None;
    NormMode norm_mode = NormMode::MulInv255;
    CpuNormMode cpu_norm_mode = CpuNormMode::Float;
    bool alpha_from_nopad = true;
    int border_type = 1; // ncnn::BORDER_REPLICATE
    bool scale4_residual = false;
    bool merge_alpha = true;
    bool write_output = true;
    bool early_out = false;
    int tile_size = 0; // 0 -> cfg->tilesize
    int tile_step = 1;
    ncnn::Layer* bicubic_2x = nullptr;
    ncnn::Layer* bicubic_3x = nullptr;
    ncnn::Layer* bicubic_4x = nullptr;
};

inline void skeleton_cpu_normalize(const ncnn::Mat& in, ncnn::Mat& out, NormMode norm_mode, CpuNormMode cpu_norm_mode)
{
    for (int q = 0; q < 3; q++)
    {
        if (cpu_norm_mode == CpuNormMode::ByteReinterpret)
        {
            const unsigned char* iptr = in.channel(q);
            float* optr = out.channel(q);
            for (int i = 0; i < in.w * in.h; i++)
                optr[i] = iptr[i] / 255.f;
        }
        else
        {
            const float* ptr = in.channel(q);
            float* outptr = out.channel(q);
            for (int i = 0; i < in.w * in.h; i++)
                *outptr++ = skeleton_norm(norm_mode, *ptr++);
        }
    }
}

inline void skeleton_cpu_alpha(
    int scale,
    ncnn::Layer* bicubic_2x,
    ncnn::Layer* bicubic_3x,
    ncnn::Layer* bicubic_4x,
    const ncnn::Mat& in_alpha_tile,
    ncnn::Mat& out_alpha_tile,
    const ncnn::Option& opt)
{
    if (scale == 1)
    {
        out_alpha_tile = in_alpha_tile;
    }
    if (scale == 2)
    {
        bicubic_2x->forward(in_alpha_tile, out_alpha_tile, opt);
    }
    if (scale == 3)
    {
        bicubic_3x->forward(in_alpha_tile, out_alpha_tile, opt);
    }
    if (scale == 4)
    {
        bicubic_4x->forward(in_alpha_tile, out_alpha_tile, opt);
    }
}

// CPU 单次前向钩子：对单个图块（TTA 时为某个方向）执行一次模型前向。
template <typename Forward>
int skeleton_cpu(
    const CpuSkeletonConfig& sc,
    const ncnn::Mat& inimage,
    ncnn::Mat& outimage,
    Forward forward,
    std::function<void(const ncnn::Mat&, ncnn::Mat&, const CpuTileContext&)> custom_postproc = nullptr)
{
    const BackendConfig& cfg = *sc.cfg;
    const ncnn::Net& net = *sc.net;

    if (sc.early_out && cfg.noise == -1 && cfg.scale == 1)
    {
        outimage = inimage;
        return 0;
    }

    const unsigned char* pixeldata = (const unsigned char*)inimage.data;
    const int w = inimage.w;
    const int h = inimage.h;
    const int channels = inimage.elempack;
    const int scale = cfg.scale;
    const int prepadding = cfg.prepadding;

    const int TILE_SIZE_X = sc.tile_size > 0 ? sc.tile_size : cfg.tilesize;
    const int TILE_SIZE_Y = TILE_SIZE_X;

    ncnn::Option opt = net.opt;

    // each tile
    const int xtiles = (w + TILE_SIZE_X - 1) / TILE_SIZE_X;
    const int ytiles = (h + TILE_SIZE_Y - 1) / TILE_SIZE_Y;

    for (int yi = 0; yi + sc.tile_step - 1 < ytiles; yi += sc.tile_step)
    {
        const int tile_h_nopad = std::min((yi + 1) * TILE_SIZE_Y, h) - yi * TILE_SIZE_Y;

        int prepadding_bottom = prepadding + skeleton_prepad_extra(sc.prepad_rule, scale, tile_h_nopad);

        int in_tile_y0 = std::max(yi * TILE_SIZE_Y - prepadding, 0);
        int in_tile_y1 = std::min((yi + 1) * TILE_SIZE_Y + prepadding_bottom, h);

        for (int xi = 0; xi + sc.tile_step - 1 < xtiles; xi += sc.tile_step)
        {
            const int tile_w_nopad = std::min((xi + 1) * TILE_SIZE_X, w) - xi * TILE_SIZE_X;

            int prepadding_right = prepadding + skeleton_prepad_extra(sc.prepad_rule, scale, tile_w_nopad);

            int in_tile_x0 = std::max(xi * TILE_SIZE_X - prepadding, 0);
            int in_tile_x1 = std::min((xi + 1) * TILE_SIZE_X + prepadding_right, w);

            // crop tile
            ncnn::Mat in, in_nopad;
            {
                if (channels == 3)
                {
                    in = ncnn::Mat::from_pixels_roi(pixeldata, ncnn::Mat::PIXEL_RGB, w, h, in_tile_x0, in_tile_y0, in_tile_x1 - in_tile_x0, in_tile_y1 - in_tile_y0);
                }
                if (channels == 4)
                {
                    if (sc.alpha_from_nopad)
                    {
                        in_nopad = ncnn::Mat::from_pixels_roi(pixeldata, ncnn::Mat::PIXEL_RGBA, w, h, xi * TILE_SIZE_X, yi * TILE_SIZE_Y, tile_w_nopad, tile_h_nopad);
                    }
                    in = ncnn::Mat::from_pixels_roi(pixeldata, ncnn::Mat::PIXEL_RGBA, w, h, in_tile_x0, in_tile_y0, in_tile_x1 - in_tile_x0, in_tile_y1 - in_tile_y0);
                }
            }

            ncnn::Mat out;

            if (sc.tta_mode)
            {
                // split alpha and preproc
                ncnn::Mat in_tile[8];
                ncnn::Mat in_alpha_tile;
                {
                    in_tile[0].create(in.w, in.h, 3);
                    skeleton_cpu_normalize(in, in_tile[0], sc.norm_mode, sc.cpu_norm_mode);

                    if (channels == 4 && sc.merge_alpha)
                    {
                        in_alpha_tile = (sc.alpha_from_nopad ? in_nopad : in).channel_range(3, 1).clone();
                    }
                }

                // border padding
                int pad_top, pad_left;
                {
                    pad_top = std::max(prepadding - yi * TILE_SIZE_Y, 0);
                    int pad_bottom = std::max(std::min((yi + 1) * TILE_SIZE_Y + prepadding_bottom - h, prepadding_bottom), 0);
                    pad_left = std::max(prepadding - xi * TILE_SIZE_X, 0);
                    int pad_right = std::max(std::min((xi + 1) * TILE_SIZE_X + prepadding_right - w, prepadding_right), 0);

                    ncnn::Mat in_tile_padded;
                    ncnn::copy_make_border(in_tile[0], in_tile_padded, pad_top, pad_bottom, pad_left, pad_right, sc.border_type, 0.f, opt);
                    in_tile[0] = in_tile_padded;
                }

                // the other 7 directions
                {
                    in_tile[1].create(in_tile[0].w, in_tile[0].h, 3);
                    in_tile[2].create(in_tile[0].w, in_tile[0].h, 3);
                    in_tile[3].create(in_tile[0].w, in_tile[0].h, 3);
                    in_tile[4].create(in_tile[0].h, in_tile[0].w, 3);
                    in_tile[5].create(in_tile[0].h, in_tile[0].w, 3);
                    in_tile[6].create(in_tile[0].h, in_tile[0].w, 3);
                    in_tile[7].create(in_tile[0].h, in_tile[0].w, 3);

                    for (int q = 0; q < 3; q++)
                    {
                        const ncnn::Mat in_tile_0 = in_tile[0].channel(q);
                        ncnn::Mat in_tile_1 = in_tile[1].channel(q);
                        ncnn::Mat in_tile_2 = in_tile[2].channel(q);
                        ncnn::Mat in_tile_3 = in_tile[3].channel(q);
                        ncnn::Mat in_tile_4 = in_tile[4].channel(q);
                        ncnn::Mat in_tile_5 = in_tile[5].channel(q);
                        ncnn::Mat in_tile_6 = in_tile[6].channel(q);
                        ncnn::Mat in_tile_7 = in_tile[7].channel(q);

                        for (int i = 0; i < in_tile[0].h; i++)
                        {
                            const float* outptr0 = in_tile_0.row(i);
                            float* outptr1 = in_tile_1.row(in_tile[0].h - 1 - i);
                            float* outptr2 = in_tile_2.row(i) + in_tile[0].w - 1;
                            float* outptr3 = in_tile_3.row(in_tile[0].h - 1 - i) + in_tile[0].w - 1;

                            for (int j = 0; j < in_tile[0].w; j++)
                            {
                                float* outptr4 = in_tile_4.row(j) + i;
                                float* outptr5 = in_tile_5.row(in_tile[0].w - 1 - j) + i;
                                float* outptr6 = in_tile_6.row(j) + in_tile[0].h - 1 - i;
                                float* outptr7 = in_tile_7.row(in_tile[0].w - 1 - j) + in_tile[0].h - 1 - i;

                                float v = *outptr0++;

                                *outptr1++ = v;
                                *outptr2-- = v;
                                *outptr3-- = v;
                                *outptr4 = v;
                                *outptr5 = v;
                                *outptr6 = v;
                                *outptr7 = v;
                            }
                        }
                    }
                }

                // forward
                ncnn::Mat out_tile[8];
                for (int ti = 0; ti < 8; ti++)
                {
                    forward(in_tile[ti], out_tile[ti], ti, yi, xi);
                }

                ncnn::Mat out_alpha_tile;
                if (channels == 4 && sc.merge_alpha)
                {
                    skeleton_cpu_alpha(scale, sc.bicubic_2x, sc.bicubic_3x, sc.bicubic_4x, in_alpha_tile, out_alpha_tile, opt);
                }

                if (sc.write_output)
                {
                    if (custom_postproc)
                    {
                        CpuTileContext ctx;
                        ctx.in_tile = &in_tile[0];
                        ctx.w = w;
                        ctx.h = h;
                        ctx.channels = channels;
                        ctx.xi = xi;
                        ctx.yi = yi;
                        ctx.tile_w_nopad = tile_w_nopad;
                        ctx.tile_h_nopad = tile_h_nopad;
                        ctx.pad_left = pad_left;
                        ctx.pad_top = pad_top;
                        ctx.tile_size = TILE_SIZE_X;
                        ctx.scale = scale;
                        custom_postproc(out_tile[0], outimage, ctx);
                    }
                    else
                    {
                        // postproc and merge alpha
                        out.create(tile_w_nopad * scale, tile_h_nopad * scale, channels);
                        for (int q = 0; q < 3; q++)
                        {
                            const ncnn::Mat out_tile_0 = out_tile[0].channel(q);
                            const ncnn::Mat out_tile_1 = out_tile[1].channel(q);
                            const ncnn::Mat out_tile_2 = out_tile[2].channel(q);
                            const ncnn::Mat out_tile_3 = out_tile[3].channel(q);
                            const ncnn::Mat out_tile_4 = out_tile[4].channel(q);
                            const ncnn::Mat out_tile_5 = out_tile[5].channel(q);
                            const ncnn::Mat out_tile_6 = out_tile[6].channel(q);
                            const ncnn::Mat out_tile_7 = out_tile[7].channel(q);
                            float* outptr = out.channel(q);

                            for (int i = 0; i < out.h; i++)
                            {
                                const float* ptr0 = out_tile_0.row(i);
                                const float* ptr1 = out_tile_1.row(out_tile[0].h - 1 - i);
                                const float* ptr2 = out_tile_2.row(i) + out_tile[0].w - 1;
                                const float* ptr3 = out_tile_3.row(out_tile[0].h - 1 - i) + out_tile[0].w - 1;
                                const float* inptr = (sc.scale4_residual && scale == 4)
                                                         ? in_tile[0].channel(q).row(prepadding + i / 4) + prepadding
                                                         : nullptr;

                                for (int j = 0; j < out.w; j++)
                                {
                                    const float* ptr4 = out_tile_4.row(j) + i;
                                    const float* ptr5 = out_tile_5.row(out_tile[0].w - 1 - j) + i;
                                    const float* ptr6 = out_tile_6.row(j) + out_tile[0].h - 1 - i;
                                    const float* ptr7 = out_tile_7.row(out_tile[0].w - 1 - j) + out_tile[0].h - 1 - i;

                                    float v = (*ptr0++ + *ptr1++ + *ptr2-- + *ptr3-- + *ptr4 + *ptr5 + *ptr6 + *ptr7) / 8;

                                    if (inptr)
                                        *outptr++ = skeleton_denorm(cfg.pro, v + inptr[j / 4]) + 0.5f;
                                    else
                                        *outptr++ = skeleton_denorm(cfg.pro, v) + 0.5f;
                                }
                            }
                        }

                        if (channels == 4 && sc.merge_alpha)
                        {
                            memcpy(out.channel_range(3, 1), out_alpha_tile, out_alpha_tile.total() * sizeof(float));
                        }
                    }
                }
            }
            else
            {
                // split alpha and preproc
                ncnn::Mat in_tile;
                ncnn::Mat in_alpha_tile;
                {
                    in_tile.create(in.w, in.h, 3);
                    skeleton_cpu_normalize(in, in_tile, sc.norm_mode, sc.cpu_norm_mode);

                    if (channels == 4 && sc.merge_alpha)
                    {
                        in_alpha_tile = (sc.alpha_from_nopad ? in_nopad : in).channel_range(3, 1).clone();
                    }
                }

                // border padding
                int pad_top, pad_left;
                {
                    pad_top = std::max(prepadding - yi * TILE_SIZE_Y, 0);
                    int pad_bottom = std::max(std::min((yi + 1) * TILE_SIZE_Y + prepadding_bottom - h, prepadding_bottom), 0);
                    pad_left = std::max(prepadding - xi * TILE_SIZE_X, 0);
                    int pad_right = std::max(std::min((xi + 1) * TILE_SIZE_X + prepadding_right - w, prepadding_right), 0);

                    ncnn::Mat in_tile_padded;
                    ncnn::copy_make_border(in_tile, in_tile_padded, pad_top, pad_bottom, pad_left, pad_right, sc.border_type, 0.f, opt);
                    in_tile = in_tile_padded;
                }

                // forward
                ncnn::Mat out_tile;
                forward(in_tile, out_tile, 0, yi, xi);

                ncnn::Mat out_alpha_tile;
                if (channels == 4 && sc.merge_alpha)
                {
                    skeleton_cpu_alpha(scale, sc.bicubic_2x, sc.bicubic_3x, sc.bicubic_4x, in_alpha_tile, out_alpha_tile, opt);
                }

                if (sc.write_output)
                {
                    if (custom_postproc)
                    {
                        CpuTileContext ctx;
                        ctx.in_tile = &in_tile;
                        ctx.w = w;
                        ctx.h = h;
                        ctx.channels = channels;
                        ctx.xi = xi;
                        ctx.yi = yi;
                        ctx.tile_w_nopad = tile_w_nopad;
                        ctx.tile_h_nopad = tile_h_nopad;
                        ctx.pad_left = pad_left;
                        ctx.pad_top = pad_top;
                        ctx.tile_size = TILE_SIZE_X;
                        ctx.scale = scale;
                        custom_postproc(out_tile, outimage, ctx);
                    }
                    else
                    {
                        // postproc and merge alpha
                        out.create(tile_w_nopad * scale, tile_h_nopad * scale, channels);
                        if (sc.scale4_residual && scale == 4)
                        {
                            for (int q = 0; q < 3; q++)
                            {
                                float* outptr = out.channel(q);

                                for (int i = 0; i < out.h; i++)
                                {
                                    const float* inptr = in_tile.channel(q).row(prepadding + i / 4) + prepadding;
                                    const float* ptr = out_tile.channel(q).row(i);

                                    for (int j = 0; j < out.w; j++)
                                    {
                                        *outptr++ = skeleton_denorm(cfg.pro, *ptr++ + inptr[j / 4]) + 0.5f;
                                    }
                                }
                            }
                        }
                        else
                        {
                            for (int q = 0; q < 3; q++)
                            {
                                float* outptr = out.channel(q);

                                for (int i = 0; i < out.h; i++)
                                {
                                    const float* ptr = out_tile.channel(q).row(i);

                                    for (int j = 0; j < out.w; j++)
                                    {
                                        *outptr++ = skeleton_denorm(cfg.pro, *ptr++) + 0.5f;
                                    }
                                }
                            }
                        }

                        if (channels == 4 && sc.merge_alpha)
                        {
                            memcpy(out.channel_range(3, 1), out_alpha_tile, out_alpha_tile.total() * sizeof(float));
                        }
                    }
                }
            }

            if (sc.write_output && !custom_postproc)
            {
                if (channels == 3)
                {
                    out.to_pixels((unsigned char*)outimage.data + (size_t)yi * scale * TILE_SIZE_Y * w * scale * channels + xi * scale * TILE_SIZE_X * channels, ncnn::Mat::PIXEL_RGB, w * scale * channels);
                }
                if (channels == 4)
                {
                    out.to_pixels((unsigned char*)outimage.data + (size_t)yi * scale * TILE_SIZE_Y * w * scale * channels + xi * scale * TILE_SIZE_X * channels, ncnn::Mat::PIXEL_RGBA, w * scale * channels);
                }
            }
        }
    }

    return 0;
}

} // namespace iu

#endif // MODEL_SKELETON_H
