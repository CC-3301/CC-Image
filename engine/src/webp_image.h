#ifndef WEBP_IMAGE_H
#define WEBP_IMAGE_H

// webp image decoder and encoder with libwebp
// 适配自 nihui/realcugan-ncnn-vulkan（MIT），改动：
//   1. 解码输出统一 RGB(A) 通道序（原 Windows 分支为 BGR(A)，配合 WIC；本引擎用 stb，全链路 RGB）
//   2. 编码只产出内存字节（写盘由调用方统一走临时文件流程），有损质量参数 0-100
#include <stdio.h>
#include <stdlib.h>
#include <vector>
#include "webp/decode.h"
#include "webp/encode.h"

unsigned char* webp_load(const unsigned char* buffer, int len, int* w, int* h, int* c)
{
    unsigned char* pixeldata = 0;

    WebPDecoderConfig config;
    WebPInitDecoderConfig(&config);

    if (WebPGetFeatures(buffer, len, &config.input) != VP8_STATUS_OK)
        return NULL;

    int width = config.input.width;
    int height = config.input.height;
    int channels = config.input.has_alpha ? 4 : 3;

    pixeldata = (unsigned char*)malloc((size_t)width * height * channels);
    if (!pixeldata)
        return NULL;

    config.output.colorspace = channels == 4 ? MODE_RGBA : MODE_RGB;

    config.output.u.RGBA.stride = width * channels;
    config.output.u.RGBA.size = width * height * channels;
    config.output.u.RGBA.rgba = pixeldata;
    config.output.is_external_memory = 1;

    if (WebPDecode(buffer, len, &config) != VP8_STATUS_OK)
    {
        free(pixeldata);
        return NULL;
    }

    *w = width;
    *h = height;
    *c = channels;

    return pixeldata;
}

// 内存编码：成功返回 true 且 out 为编码后的字节；失败返回 false
// lossless 为真时忽略 quality；通道数只支持 3（RGB）/ 4（RGBA）
static bool webp_encode(const unsigned char* pixeldata, int w, int h, int c, float quality, bool lossless,
                        std::vector<unsigned char>& out)
{
    uint8_t* output = 0;
    size_t length = 0;

    if (lossless)
    {
        if (c == 3)
            length = WebPEncodeLosslessRGB(pixeldata, w, h, w * 3, &output);
        else if (c == 4)
            length = WebPEncodeLosslessRGBA(pixeldata, w, h, w * 4, &output);
    }
    else if (c == 3)
    {
        // 有损编码，quality 0-100
        length = WebPEncodeRGB(pixeldata, w, h, w * 3, quality, &output);
    }
    else if (c == 4)
    {
        // RGBA 有损编码（alpha 保留）
        length = WebPEncodeRGBA(pixeldata, w, h, w * 4, quality, &output);
    }

    if (length == 0)
    {
        if (output) WebPFree(output);
        return false;
    }
    out.assign(output, output + length);
    WebPFree(output);
    return true;
}

#endif // WEBP_IMAGE_H
