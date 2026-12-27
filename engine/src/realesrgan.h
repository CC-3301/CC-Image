// realesrgan implemented with ncnn library

#ifndef REALESRGAN_H
#define REALESRGAN_H

#include <string>

// ncnn
#include "net.h"
#include "gpu.h"
#include "layer.h"
#include "model_skeleton.h"

class RealESRGAN
{
public:
    RealESRGAN(int gpuid, int num_threads, bool tta_mode = false);
    ~RealESRGAN();

    int load(const std::wstring& parampath, const std::wstring& modelpath);

    int process(const ncnn::Mat& inimage, ncnn::Mat& outimage) const;


    int process_cpu(const ncnn::Mat& inimage, ncnn::Mat& outimage) const;

public:
    // 共用配置（scale / tilesize / prepadding）
    iu::BackendConfig cfg;

private:
    ncnn::Net net;
    ncnn::Pipeline* realesrgan_preproc;
    ncnn::Pipeline* realesrgan_postproc;
    ncnn::Layer* bicubic_2x;
    ncnn::Layer* bicubic_3x;
    ncnn::Layer* bicubic_4x;
    bool tta_mode;

    // 释放当前已加载的权重与全部管线（load() 开头与析构共用）
    void release();
};

#endif // REALESRGAN_H
