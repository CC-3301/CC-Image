#ifndef JPEG_IMAGE_H
#define JPEG_IMAGE_H
// JPEG 编码（libjpeg-turbo）：只供格式转换模式的 JPG 输出使用
// 固定项：优化哈夫曼表打开、DCT 方式 ISLOW、不写入任何元数据
#include <stdio.h>
#include <stdlib.h>
#include <setjmp.h>
#include <jpeglib.h>

struct CiJpegErrorMgr
{
    struct jpeg_error_mgr pub;
    jmp_buf jump;
};

static void ci_jpeg_error_exit(j_common_ptr cinfo)
{
    CiJpegErrorMgr* err = (CiJpegErrorMgr*)cinfo->err;
    longjmp(err->jump, 1);
}

static void ci_jpeg_output_message(j_common_ptr)
{
}

// 输入为 RGB；subsampling：0 = 4:4:4，1 = 4:2:2，2 = 4:2:0
// 成功返回 true，*outbuf 为 malloc 出的编码缓冲（调用方 free）；失败返回 false
static bool jpeg_encode_rgb(const unsigned char* rgb, int w, int h, int quality, int subsampling,
                            unsigned char** outbuf, unsigned long* outsize)
{
    jpeg_compress_struct cinfo;
    CiJpegErrorMgr jerr;
    unsigned char* volatile buf = NULL;
    unsigned long size = 0;

    cinfo.err = jpeg_std_error(&jerr.pub);
    jerr.pub.error_exit = ci_jpeg_error_exit;
    jerr.pub.output_message = ci_jpeg_output_message;
    if (setjmp(jerr.jump))
    {
        jpeg_destroy_compress(&cinfo);
        if (buf)
            free((void*)buf);
        return false;
    }
    jpeg_create_compress(&cinfo);
    jpeg_mem_dest(&cinfo, (unsigned char**)&buf, &size);

    cinfo.image_width = (JDIMENSION)w;
    cinfo.image_height = (JDIMENSION)h;
    cinfo.input_components = 3;
    cinfo.in_color_space = JCS_RGB;
    jpeg_set_defaults(&cinfo);
    jpeg_set_quality(&cinfo, quality, TRUE);
    cinfo.dct_method = JDCT_ISLOW;
    cinfo.optimize_coding = TRUE;

    // 二次采样系数：亮度分量的 h/v 采样因子，色度分量恒为 1
    int h_samp = (subsampling == 0) ? 1 : 2;
    int v_samp = (subsampling == 2) ? 2 : 1;
    cinfo.comp_info[0].h_samp_factor = h_samp;
    cinfo.comp_info[0].v_samp_factor = v_samp;
    for (int ci = 1; ci < cinfo.num_components; ci++)
    {
        cinfo.comp_info[ci].h_samp_factor = 1;
        cinfo.comp_info[ci].v_samp_factor = 1;
    }

    jpeg_start_compress(&cinfo, TRUE);
    while (cinfo.next_scanline < cinfo.image_height)
    {
        JSAMPROW row = (JSAMPROW)(rgb + (size_t)cinfo.next_scanline * (size_t)w * 3);
        jpeg_write_scanlines(&cinfo, &row, 1);
    }
    jpeg_finish_compress(&cinfo);
    jpeg_destroy_compress(&cinfo);

    if (size == 0 || !buf)
    {
        if (buf)
            free((void*)buf);
        return false;
    }
    *outbuf = (unsigned char*)buf;
    *outsize = size;
    return true;
}

#endif // JPEG_IMAGE_H
