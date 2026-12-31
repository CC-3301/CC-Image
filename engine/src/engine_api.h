// iu_engine.dll 对外导出面（工单 27：引擎与 GUI 融合，进程内调用）
// 行协议与原 CLI 进程版字节一致：progress d/t / <in> -> <out> done / done，
// 退出码 0 成功 / 1 参数错误 / 2 模型或推理失败 / 3 IO 错误 / 4 已取消。
#ifndef IU_ENGINE_API_H
#define IU_ENGINE_API_H

#ifdef IU_ENGINE_BUILDING
#if _WIN32
#define IU_API extern "C" __declspec(dllexport)
#else
#define IU_API extern "C" __attribute__((visibility("default")))
#endif
#else
#define IU_API extern "C"
#endif

// 行回调：line_utf8 为一行输出（含结尾 '\n'，UTF-8 编码，可能含文件路径）。
// user 为调用方透传上下文；回调在 iu_run 调用线程上同步触发，引擎不并发输出。
typedef void (*iu_line_cb)(const char* line_utf8, void* user);

// 请求取消当前任务（协作式）：置位内部原子标志，可在任意线程调用；iu_run 入口复位。
// 检查点：每个文件开始前、每轮模型推理前、每轮推理结束后编码写盘前；取消时当前文件不编码不写盘，
// 已完成文件的产物保留，剩余文件跳过。
IU_API void iu_request_cancel(void);

// 运行一次超分任务（同步，完成后返回）。
// argv[0] 为程序名占位，参数解析从 argv[1] 开始；参数语义与原 CLI 完全一致。
// 非线程安全：同一进程内请串行调用。
// 返回退出码：0 / 1 / 2 / 3 / 4（含义见文件头）。
IU_API int iu_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb, void* user);

// 只读模型查询面：成功返回 0，每个模型经 out_cb 输出一行 UTF-8 JSON（含结尾 '\n'）；
// 字段：id/display/group/arch/dir/scales/prepad/inBlob/outBlob/tileauto/denoise，
// 以及 denoiseLevels（可用降噪档位升序，0=无 1=低 2=中 3=高）与 denoiseAuto（AUTO 资格：四档齐备）。
// 清单不可读或为空返回 1。models_dir 为空时按缺省顺序定位（引擎目录/models > 引擎上级/models > CWD/models）。
// 非线程安全：与 iu_run 串行调用。
IU_API int iu_list_models(const wchar_t* models_dir, iu_line_cb out_cb, void* user);

// 只读计划查询面：与 iu_run 走同一段 argv 解析、校验与计划（需要模型时读取 manifest.conf），
// 不加载模型权重、不探测 GPU、不读写图像文件；成功返回 0 并经 out_cb 输出一行 UTF-8 JSON 计划；
// 参数错误返回 1 并经 err_cb 输出与 iu_run 相同的错误行。
IU_API int iu_plan_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb, void* user);

#endif // IU_ENGINE_API_H
