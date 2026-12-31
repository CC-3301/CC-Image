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

// 事件回调：event_json 为一条 UTF-8 JSON 对象（含结尾 '\n'），调用线程与行回调相同。
// 固定字段 kind：
//   "progress"      done/total（已完成文件数 / 总文件数）
//   "file_done"     input/output（单文件完成）
//   "file_skipped"  input/output（输出已存在且 --on-exist skip）
//   "file_failed"   code/path/message（单文件失败；path 为该失败对应的输入或产物路径，
//                   message 为原始错误文本 "<原因>: <path>"，与命令行 stderr 的失败行一致）
//   "task_done"     无附加字段（整次任务成功收尾）
//   "error"         code/exit_code（任务级错误：参数、计划、IO、异常）
// code 为稳定错误码（snake_case 字符串，只增不改）：
//   参数/计划：unknown_argument / missing_input / size_mode_conflict / invalid_target_size /
//     invalid_format / convert_requires_format / invalid_quality / invalid_tilesize /
//     invalid_denoise / invalid_down_filter / invalid_suffix / invalid_subsampling /
//     invalid_png_alpha / invalid_on_exist / unknown_model / denoise_auto_requires_full_ladder /
//     denoise_unsupported / no_model_requires_denoise_none / unsupported_scale /
//     invalid_scale_no_model / models_manifest_unreadable
//   任务级：no_input_images / output_would_overwrite_input / outputs_collide /
//     output_dir_create_failed / input_type_unsupported / input_not_readable /
//     invalid_gpu_device / filesystem_error / internal_error
//   单文件失败：input_open_failed / input_read_failed / decode_failed / out_of_memory /
//     output_path_is_input / output_path_already_written / model_load_failed /
//     inference_failed / resize_failed / encode_failed / output_write_failed
typedef void (*iu_event_cb)(const char* event_json, void* user);

// 请求取消当前任务（协作式）：置位内部原子标志，可在任意线程调用；iu_run 入口复位。
// 检查点：每个文件开始前、每轮模型推理前、每轮推理结束后编码写盘前；取消时当前文件不编码不写盘，
// 已完成文件的产物保留，剩余文件跳过。
IU_API void iu_request_cancel(void);

// 运行一次超分任务（同步，完成后返回）。
// argv[0] 为程序名占位，参数解析从 argv[1] 开始；参数语义与原 CLI 完全一致。
// 非线程安全：同一进程内请串行调用。
// 返回退出码：0 / 1 / 2 / 3 / 4（含义见文件头）。
IU_API int iu_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb, void* user);

// 带结构化事件的任务执行面：解析、执行与退出码同 iu_run；额外经 event_cb 输出结构化事件。
// 事件模式下由事件承载的结果行（进度、逐文件完成/跳过/失败、收尾 done）不再经行回调输出，
// 其余人读输出（警告、明细、汇总与参数错误行）照旧经 out_cb/err_cb 输出。
IU_API int iu_run_events(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb,
                         iu_event_cb event_cb, void* user);

// 只读模型查询面：成功返回 0，每个模型经 out_cb 输出一行 UTF-8 JSON（含结尾 '\n'）；
// 字段：id/display/group/arch/dir/scales/prepad/inBlob/outBlob/tileauto/denoise，
// 以及 denoiseLevels（可用降噪档位升序，0=无 1=低 2=中 3=高）与 denoiseAuto（AUTO 资格：四档齐备）。
// 清单不可读或为空返回 1。models_dir 为空时按缺省顺序定位（引擎目录/models > 引擎上级/models > CWD/models）。
// 非线程安全：与 iu_run 串行调用。
IU_API int iu_list_models(const wchar_t* models_dir, iu_line_cb out_cb, void* user);

// 只读计划查询面：与 iu_run 走同一段 argv 解析、校验与计划（需要模型时读取 manifest.conf），
// 不加载模型权重、不探测 GPU、不读写图像文件；成功返回 0 并经 out_cb 输出一行 UTF-8 JSON 计划；
// 参数错误返回 1，经 err_cb 输出与 iu_run 相同的错误行，并经 event_cb 输出一条 error 事件（含稳定错误码）。
IU_API int iu_plan_run(int argc, const wchar_t* const* argv, iu_line_cb out_cb, iu_line_cb err_cb,
                       iu_event_cb event_cb, void* user);

#endif // IU_ENGINE_API_H
