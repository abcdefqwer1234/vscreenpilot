using VScreenPilot.Platform.Displays;

namespace VScreenPilot.Session;

/// <summary>
/// 显示模式：
/// - virtual：挂载 VDD，边界限制在虚拟屏；
/// - physical：不挂 VDD，直接使用主屏工作区（不隔离用户桌面）；
/// - auto：优先 virtual，VDD 不可用且显式允许时回退 physical，只回退一次。
/// </summary>
internal enum DisplayMode
{
    Virtual,
    Physical,
    Auto,
}

/// <summary>工作区只读快照；virtual 模式为当前虚拟屏，physical 模式为主屏工作区。</summary>
internal sealed record WorkArea(
    int X, int Y, int Width, int Height, int Dpi, string Device, DisplayMode Mode)
{
    public bool ContainsPoint(int x, int y) =>
        x >= X && x < (long)X + Width && y >= Y && y < (long)Y + Height;

    public bool ContainsCenter(long centerX, long centerY) => ContainsPoint((int)centerX, (int)centerY);
}

/// <summary>virtual/physical 共用的工作区抽象；边界校验不应直接依赖 VDD。</summary>
internal interface IWorkAreaProvider
{
    DisplayMode Mode { get; }
    DisplayMode EffectiveMode { get; }
    bool IsPhysical { get; }
    bool DisplayReady { get; }
    WorkArea? CurrentWorkArea { get; }
    DisplayInfo? OwnDisplay();
}
