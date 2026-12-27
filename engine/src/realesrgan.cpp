// realesrgan implemented with ncnn library

#include "realesrgan.h"
#include "iu_log.h" // 统一日志出口（经引擎回调交宿主显示，不直写 stderr；lessons §1.3）

#include <algorithm>
#include <vector>

#include "realesrgan_preproc.comp.hex.h"
#include "realesrgan_postproc.comp.hex.h"
#include "realesrgan_preproc_tta.comp.hex.h"
#include "realesrgan_postproc_tta.comp.hex.h"

RealESRGAN::RealESRGAN(int gpuid, int num_threads, bool _tta_mode)
{
    // 适配：CPU 路径（-g -1）由 process_cpu 支撑；fp16/int8/sgemm 仅 GPU 启用
    // 线程数由引擎侧统一传入（原先落到 ncnn 默认值，与 waifu2x/cugan 不一致）
    net.opt.num_threads = num_threads;
    net.opt.use_vulkan_compute = gpuid != -1;
    net.opt.use_fp16_packed = gpuid != -1;
    net.opt.use_fp16_storage = gpuid != -1;
    net.opt.use_fp16_arithmetic = false;
    net.opt.use_int8_storage = false;
    net.opt.use_int8_arithmetic = false;
    net.opt.use_sgemm_convolution = gpuid != -1;

    if (gpuid != -1)
        net.set_vulkan_device(gpuid);

    realesrgan_preproc = 0;
    realesrgan_postproc = 0;
    bicubic_2x = 0;
    bicubic_3x = 0;
    bicubic_4x = 0;
    tta_mode = _tta_mode;
}

RealESRGAN::~RealESRGAN()
{
    release();
}

// 释放当前已加载的权重与全部管线：析构与 load() 开头共用。
// ncnn 的 load_param 不清空已有层（逐行追加），旧 Pipeline / Interp 层也会泄漏，
// 所以「切倍数 / 切降噪档」的重复加载必须先释放。
void RealESRGAN::release()
{
    net.clear();

    delete realesrgan_preproc;
    realesrgan_preproc = 0;
    delete realesrgan_postproc;
    realesrgan_postproc = 0;

    if (bicubic_2x)
    {
        bicubic_2x->destroy_pipeline(net.opt);
        delete bicubic_2x;
        bicubic_2x = 0;
    }

    if (bicubic_3x)
    {
        bicubic_3x->destroy_pipeline(net.opt);
        delete bicubic_3x;
        bicubic_3x = 0;
    }

    if (bicubic_4x)
    {
        bicubic_4x->destroy_pipeline(net.opt);
        delete bicubic_4x;
        bicubic_4x = 0;
    }
}

int RealESRGAN::load(const std::wstring& parampath, const std::wstring& modelpath)
{
    release(); // 切倍数 / 切降噪档的重复加载：先丢掉上一次的权重与管线

    {
        FILE* fp = iu_fopen(parampath, "rb");
        if (!fp)
        {
            iu_log_path_error("cannot open model file: ", parampath);
            return -1;
        }

        // ncnn：load_param / load_model 失败返回非 0（net.h 注释：return 0 if success）。
        // 早期丢弃返回值 → 权重缺失/截断/根本不是 ncnn 模型时仍报成功（静默坏图）
        const int pret = net.load_param(fp);

        fclose(fp);

        if (pret != 0)
            return -1;
    }
    {
        FILE* fp = iu_fopen(modelpath, "rb");
        if (!fp)
        {
            iu_log_path_error("cannot open model file: ", modelpath);
            return -1;
        }

        const int mret = net.load_model(fp);

        fclose(fp);

        if (mret != 0)
            return -1;
    }

    // initialize preprocess and postprocess pipeline (GPU only)
    if (net.vulkan_device())
    {
        std::vector<ncnn::vk_specialization_type> specializations(1);
        specializations[0].i = 0; // RGB 适配

        realesrgan_preproc = new ncnn::Pipeline(net.vulkan_device());
        realesrgan_preproc->set_optimal_local_size_xyz(32, 32, 3);

        realesrgan_postproc = new ncnn::Pipeline(net.vulkan_device());
        realesrgan_postproc->set_optimal_local_size_xyz(32, 32, 3);

        {
            static std::vector<uint32_t> spirv;
            static ncnn::Mutex lock;
            {
                ncnn::MutexLockGuard guard(lock);
                if (spirv.empty())
                {
                    if (tta_mode)
                        compile_spirv_module(realesrgan_preproc_tta_comp_data, sizeof(realesrgan_preproc_tta_comp_data), net.opt, spirv);
                    else
                        compile_spirv_module(realesrgan_preproc_comp_data, sizeof(realesrgan_preproc_comp_data), net.opt, spirv);
                }
            }
            realesrgan_preproc->create(spirv.data(), spirv.size() * 4, specializations);
        }
        {
            static std::vector<uint32_t> spirv;
            static ncnn::Mutex lock;
            {
                ncnn::MutexLockGuard guard(lock);
                if (spirv.empty())
                {
                    if (tta_mode)
                        compile_spirv_module(realesrgan_postproc_tta_comp_data, sizeof(realesrgan_postproc_tta_comp_data), net.opt, spirv);
                    else
                        compile_spirv_module(realesrgan_postproc_comp_data, sizeof(realesrgan_postproc_comp_data), net.opt, spirv);
                }
            }
            realesrgan_postproc->create(spirv.data(), spirv.size() * 4, specializations);
        }
    }

    // bicubic 2x/3x/4x for alpha channel
    {
        bicubic_2x = ncnn::create_layer("Interp");
        bicubic_2x->vkdev = net.vulkan_device();

        ncnn::ParamDict pd;
        pd.set(0, 3);// bicubic
        pd.set(1, 2.f);
        pd.set(2, 2.f);
        bicubic_2x->load_param(pd);

        bicubic_2x->create_pipeline(net.opt);
    }
    {
        bicubic_3x = ncnn::create_layer("Interp");
        bicubic_3x->vkdev = net.vulkan_device();

        ncnn::ParamDict pd;
        pd.set(0, 3);// bicubic
        pd.set(1, 3.f);
        pd.set(2, 3.f);
        bicubic_3x->load_param(pd);

        bicubic_3x->create_pipeline(net.opt);
    }
    {
        bicubic_4x = ncnn::create_layer("Interp");
        bicubic_4x->vkdev = net.vulkan_device();

        ncnn::ParamDict pd;
        pd.set(0, 3);// bicubic
        pd.set(1, 4.f);
        pd.set(2, 4.f);
        bicubic_4x->load_param(pd);

        bicubic_4x->create_pipeline(net.opt);
    }

    return 0;
}

int RealESRGAN::process(const ncnn::Mat& inimage, ncnn::Mat& outimage) const
{
    // 适配：CPU 路径分发（官方实现仅 GPU）
    if (!net.vulkan_device())
        return process_cpu(inimage, outimage);

    const ncnn::VulkanDevice* vkdev = net.vulkan_device();
    ncnn::VkAllocator* blob_vkallocator = vkdev->acquire_blob_allocator();
    ncnn::VkAllocator* staging_vkallocator = vkdev->acquire_staging_allocator();

    ncnn::Option opt = net.opt;
    opt.blob_vkallocator = blob_vkallocator;
    opt.workspace_vkallocator = blob_vkallocator;
    opt.staging_vkallocator = staging_vkallocator;

    int ret = iu::skeleton_gpu(
        vkdev, net, cfg, tta_mode,
        iu::PrepadRule::None, realesrgan_preproc, realesrgan_postproc, iu::PostprocLayout::Realesrgan,
        bicubic_2x, bicubic_3x, bicubic_4x,
        cfg.tilesize, 1, true, opt, inimage, outimage,
        [this](const ncnn::VkMat& in_tile, ncnn::VkMat& out_tile, ncnn::VkCompute& cmd,
               const ncnn::Option& opt, ncnn::VkAllocator* blob, ncnn::VkAllocator* staging,
               int ti, int yi, int xi)
        {
            (void)opt;
            (void)ti;
            (void)yi;
            (void)xi;
            ncnn::Extractor ex = net.create_extractor();
            ex.set_blob_vkallocator(blob);
            ex.set_workspace_vkallocator(blob);
            ex.set_staging_vkallocator(staging);
            ex.input("data", in_tile);
            ex.extract("output", out_tile, cmd);
            if (tta_mode)
            {
                cmd.submit_and_wait();
                cmd.reset();
            }
        });

    vkdev->reclaim_blob_allocator(blob_vkallocator);
    vkdev->reclaim_staging_allocator(staging_vkallocator);

    return ret;
}

int RealESRGAN::process_cpu(const ncnn::Mat& inimage, ncnn::Mat& outimage) const
{
    iu::CpuSkeletonConfig sc;
    sc.cfg = &cfg;
    sc.net = &net;
    sc.tta_mode = false;
    sc.prepad_rule = iu::PrepadRule::ScaleRound;
    sc.cpu_norm_mode = iu::CpuNormMode::ByteReinterpret;
    sc.alpha_from_nopad = false;
    sc.border_type = ncnn::BORDER_REPLICATE;
    sc.scale4_residual = false;
    sc.merge_alpha = false;
    sc.write_output = true;
    sc.early_out = false;
    sc.tile_size = 0;
    sc.tile_step = 1;
    sc.bicubic_2x = nullptr;
    sc.bicubic_3x = nullptr;
    sc.bicubic_4x = nullptr;

    // CPU 路径的 alpha 由引擎侧 bicubic 合并另行处理；这里只写 RGB
    auto postproc = [](const ncnn::Mat& out_f32, ncnn::Mat& outimage, const iu::CpuTileContext& ctx)
    {
        const int out_x0 = ctx.pad_left * ctx.scale;
        const int out_y0 = ctx.pad_top * ctx.scale;
        const int out_w = ctx.tile_w_nopad * ctx.scale;
        const int out_h = ctx.tile_h_nopad * ctx.scale;

        std::vector<unsigned char> full((size_t)out_f32.w * out_f32.h * 3);
        out_f32.to_pixels(full.data(), ncnn::Mat::PIXEL_RGB);

        for (int q = 0; q < ctx.channels; q++)
        {
            unsigned char* uptr = (unsigned char*)outimage.data
                + (size_t)(ctx.yi * ctx.tile_size * ctx.scale) * ctx.w * ctx.scale * ctx.channels
                + (size_t)(ctx.xi * ctx.tile_size * ctx.scale) * ctx.channels + q;
            for (int i = 0; i < out_h; i++)
            {
                for (int j = 0; j < out_w; j++)
                {
                    // full 只有 RGB 三通道，故 q>=3 时不能读 full[..*3+3]
                    const size_t si = (size_t)(out_y0 + i) * out_f32.w * 3 + (size_t)(out_x0 + j) * 3;
                    uptr[(size_t)i * ctx.w * ctx.scale * ctx.channels + (size_t)j * ctx.channels] =
                        full[si + (q < 3 ? q : 2)];
                }
            }
        }
    };

    return iu::skeleton_cpu(
        sc, inimage, outimage,
        [this](const ncnn::Mat& in_tile, ncnn::Mat& out_tile, int ti, int yi, int xi)
        {
            (void)ti;
            (void)yi;
            (void)xi;
            ncnn::Extractor ex = net.create_extractor();
            ex.input("data", in_tile);
            ex.extract("output", out_tile);
        },
        postproc);
}
