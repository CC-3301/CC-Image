// waifu2x implemented with ncnn library

#include "waifu2x.h"
#include "iu_log.h" // 统一日志出口（经引擎回调交宿主显示，不直写 stderr；lessons §1.3）

#include <algorithm>
#include <vector>

#include "waifu2x_preproc.comp.hex.h"
#include "waifu2x_postproc.comp.hex.h"
#include "waifu2x_preproc_tta.comp.hex.h"
#include "waifu2x_postproc_tta.comp.hex.h"

Waifu2x::Waifu2x(int gpuid, bool _tta_mode, int num_threads)
{
    vkdev = gpuid == -1 ? 0 : ncnn::get_gpu_device(gpuid);

    net.opt.num_threads = num_threads;

    waifu2x_preproc = 0;
    waifu2x_postproc = 0;
    bicubic_2x = 0;
    tta_mode = _tta_mode;
}

Waifu2x::~Waifu2x()
{
    release();
}

// 释放当前已加载的权重与全部管线：析构与 load() 开头共用。
// ncnn 的 load_param 不清空已有层（逐行追加），旧 Pipeline / Interp 层也会泄漏，
// 所以「切倍数 / 切降噪档」的重复加载必须先释放。
void Waifu2x::release()
{
    net.clear();

    delete waifu2x_preproc;
    waifu2x_preproc = 0;
    delete waifu2x_postproc;
    waifu2x_postproc = 0;

    if (bicubic_2x)
    {
        bicubic_2x->destroy_pipeline(net.opt);
        delete bicubic_2x;
        bicubic_2x = 0;
    }
}

int Waifu2x::load(const std::wstring& parampath, const std::wstring& modelpath)
{
    release(); // 切倍数 / 切降噪档的重复加载：先丢掉上一次的权重与管线

    net.opt.use_vulkan_compute = vkdev ? true : false;
    net.opt.use_fp16_packed = true;
    net.opt.use_fp16_storage = true;
    net.opt.use_fp16_arithmetic = false;
    net.opt.use_int8_storage = true;

    // 适配 1：新版 ncnn 的指针重载会解引用 _vkdev->info（CPU 路径传空必崩），故仅 GPU 时设置
    if (vkdev)
        net.set_vulkan_device(vkdev);
    else
    {
        // 适配 2：x86 CPU 路径 Deconvolution sgemm 分支在本机段错误（官方 nihui exe 亦然），
        // CPU 关闭 fp16/int8/sgemm，走传统 packing 分支
        net.opt.use_fp16_packed = false;
        net.opt.use_fp16_storage = false;
        net.opt.use_int8_storage = false;
        net.opt.use_sgemm_convolution = false;
    }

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

    // initialize preprocess and postprocess pipeline
    if (vkdev)
    {
        std::vector<ncnn::vk_specialization_type> specializations(1);
        specializations[0].i = 0; // 本引擎全链路 RGB（原版 Windows 下为 BGR，适配 stb 解码）

        {
            static std::vector<uint32_t> spirv;
            static ncnn::Mutex lock;
            {
                ncnn::MutexLockGuard guard(lock);
                if (spirv.empty())
                {
                    if (tta_mode)
                        compile_spirv_module(waifu2x_preproc_tta_comp_data, sizeof(waifu2x_preproc_tta_comp_data), net.opt, spirv);
                    else
                        compile_spirv_module(waifu2x_preproc_comp_data, sizeof(waifu2x_preproc_comp_data), net.opt, spirv);
                }
            }

            waifu2x_preproc = new ncnn::Pipeline(vkdev);
            waifu2x_preproc->set_optimal_local_size_xyz(8, 8, 3);
            waifu2x_preproc->create(spirv.data(), spirv.size() * 4, specializations);
        }

        {
            static std::vector<uint32_t> spirv;
            static ncnn::Mutex lock;
            {
                ncnn::MutexLockGuard guard(lock);
                if (spirv.empty())
                {
                    if (tta_mode)
                        compile_spirv_module(waifu2x_postproc_tta_comp_data, sizeof(waifu2x_postproc_tta_comp_data), net.opt, spirv);
                    else
                        compile_spirv_module(waifu2x_postproc_comp_data, sizeof(waifu2x_postproc_comp_data), net.opt, spirv);
                }
            }

            waifu2x_postproc = new ncnn::Pipeline(vkdev);
            waifu2x_postproc->set_optimal_local_size_xyz(8, 8, 3);
            waifu2x_postproc->create(spirv.data(), spirv.size() * 4, specializations);
        }
    }

    // bicubic 2x for alpha channel
    {
        bicubic_2x = ncnn::create_layer("Interp");
        if (!bicubic_2x)
            return -1;
        bicubic_2x->vkdev = vkdev;

        ncnn::ParamDict pd;
        pd.set(0, 3);// bicubic
        pd.set(1, 2.f);
        pd.set(2, 2.f);
        bicubic_2x->load_param(pd);

        bicubic_2x->create_pipeline(net.opt);
    }

    return 0;
}

int Waifu2x::process(const ncnn::Mat& inimage, ncnn::Mat& outimage) const
{
    if (!vkdev)
    {
        // cpu only
        return process_cpu(inimage, outimage);
    }

    if (cfg.noise == -1 && cfg.scale == 1)
    {
        outimage = inimage;
        return 0;
    }

    ncnn::VkAllocator* blob_vkallocator = vkdev->acquire_blob_allocator();
    ncnn::VkAllocator* staging_vkallocator = vkdev->acquire_staging_allocator();

    ncnn::Option opt = net.opt;
    opt.blob_vkallocator = blob_vkallocator;
    opt.workspace_vkallocator = blob_vkallocator;
    opt.staging_vkallocator = staging_vkallocator;

    int ret = iu::skeleton_gpu(
        vkdev, net, cfg, tta_mode,
        iu::PrepadRule::Waifu2x, waifu2x_preproc, waifu2x_postproc, iu::PostprocLayout::Standard,
        bicubic_2x, nullptr, nullptr,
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
            ex.input("Input1", in_tile);
            ex.extract("Eltwise4", out_tile, cmd);
        });

    vkdev->reclaim_blob_allocator(blob_vkallocator);
    vkdev->reclaim_staging_allocator(staging_vkallocator);

    return ret;
}

int Waifu2x::process_cpu(const ncnn::Mat& inimage, ncnn::Mat& outimage) const
{
    iu::CpuSkeletonConfig sc;
    sc.cfg = &cfg;
    sc.net = &net;
    sc.tta_mode = tta_mode;
    sc.prepad_rule = iu::PrepadRule::Waifu2x;
    sc.norm_mode = iu::NormMode::MulInv255;
    sc.alpha_from_nopad = true;
    sc.border_type = ncnn::BORDER_REPLICATE;
    sc.scale4_residual = false;
    sc.merge_alpha = true;
    sc.write_output = true;
    sc.early_out = true;
    sc.tile_size = 0;
    sc.tile_step = 1;
    sc.bicubic_2x = bicubic_2x;
    sc.bicubic_3x = nullptr;
    sc.bicubic_4x = nullptr;

    return iu::skeleton_cpu(
        sc, inimage, outimage,
        [this](const ncnn::Mat& in_tile, ncnn::Mat& out_tile, int ti, int yi, int xi)
        {
            (void)ti;
            (void)yi;
            (void)xi;
            ncnn::Extractor ex = net.create_extractor();
            ex.input("Input1", in_tile);
            ex.extract("Eltwise4", out_tile);
        });
}
