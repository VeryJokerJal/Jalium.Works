using Jalium.Works.Sdk.UI;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    internal override IReadOnlyList<EditorCommand> CreateEditorCommands() =>
    [
        new(this, "powerpoint.new-slide", "新建幻灯片", "插入 新增 new slide", _tools.NewCommand),
        new(this, "powerpoint.duplicate-slide", "复制当前幻灯片", "副本 duplicate slide", _tools.DuplicateCommand),
        new(this, "powerpoint.play", "全屏放映", "演示 播放 slide show play", _tools.PlayCommand),
        new(this, "powerpoint.protection", "放映保护", "只读 最终版 发布 密码 签名 presentation protection read only final", _tools.Protection.Toggle),
        new(this, "powerpoint.window", "窗口放映", "演示 播放 window show", _tools.PlayWindowCommand),
        new(this, "powerpoint.presenter", "演讲者视图", "放映 presenter view", _tools.PresenterCommand),
        new(this, "powerpoint.earlier", "前移幻灯片", "排序 上移 move earlier", _tools.EarlierCommand),
        new(this, "powerpoint.later", "后移幻灯片", "排序 下移 move later", _tools.LaterCommand),
        new(this, "powerpoint.hidden", "切换幻灯片隐藏状态", "取消隐藏 显示 hide slide", _tools.HiddenCommand),
        new(this, "powerpoint.layout", "幻灯片版式", "布局 layout", _tools.ToggleLayoutCommand),
        new(this, "powerpoint.design", "设计与主题", "配色 design theme", _tools.ToggleDesignCommand),
        new(this, "powerpoint.image", "插入图片", "插图 image picture", _tools.ImageCommand),
        new(this, "powerpoint.transition", "切换效果", "过渡 transition", _tools.ToggleTransitionCommand),
        new(this, "powerpoint.animation", "动画窗格", "效果 animation", _tools.ToggleAnimationsCommand),
        new(this, "powerpoint.comments", "批注", "审阅 comments", _tools.ToggleCommentsCommand),
        new(this, "powerpoint.reading-order", "阅读顺序", "辅助功能 reading order", _tools.ToggleReadingOrderCommand)
    ];
}
