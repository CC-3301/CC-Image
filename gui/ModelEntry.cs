namespace ImageUpscaleGui;

public class ModelEntry
{
    public string Id = "";
    public string Display = "";
    public string Group = "";
    public string Arch = "";
    public string Dir = "";
    public List<int> Scales = new();
    public Dictionary<int, int> Prepad = new();
    public string InBlob = "";
    public string OutBlob = "";
    public string TileAuto = "";
    public Dictionary<int, string> Denoise = new();

    // 引擎清单给出的可用降噪档位（升序，0=无 1=低 2=中 3=高）与 AUTO 资格；
    // 可用性规则只在引擎，GUI 只读清单
    public List<int> DenoiseLevels = new();
    public bool DenoiseAuto;

    // 支持降噪 = 存在 none 以外的档位（低/中/高任一）
    public bool SupportsDenoise => DenoiseLevels.Any(l => l > 0);

    // 界面下拉的档位顺序（升序，自动 = -1 在首位）
    public IEnumerable<int> DenoiseOptions => DenoiseAuto
        ? new[] { -1 }.Concat(DenoiseLevels)
        : DenoiseLevels;

    // 无记忆/记忆不可用时的默认档（结果必在 DenoiseOptions 内）——
    // 不支持降噪 → 「无」；有 AUTO 资格 → 「自动」；否则 → 最高可用档（realcugan-pro = 无/高 → 「高」）
    public int DefaultDenoiseLevel => !SupportsDenoise ? 0
        : DenoiseAuto ? -1 : DenoiseLevels.Max();

    // 降噪记忆分槽：AUTO 可用的模型（四档齐备）共用全局槽，档位不齐但支持降噪的模型用独立槽，
    // 不支持的没有槽、固定「无」
    public bool HasOwnDenoiseSlot => SupportsDenoise && !DenoiseAuto;
}
