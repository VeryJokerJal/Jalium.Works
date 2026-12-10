namespace Jalium.Works.Output;

/// <summary>The renderer could not find a usable installed, embedded, or registered font face for fixed-page text.</summary>
public sealed class FixedPageFontsUnavailableException : NotSupportedException
{
    internal FixedPageFontsUnavailableException()
        : base("固定版式输出需要已安装、内嵌或已注册的静态 OpenType 字体。") { }
}
