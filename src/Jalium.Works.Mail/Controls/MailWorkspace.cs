using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;

namespace Jalium.Works.Mail;

public static partial class MailSdk
{
    /// <summary>Loads the replaceable default MailWorkspace template in a Jalium application.</summary>
    public static ResourceDictionary CreateTheme() => WorksTheme.Load(typeof(MailWorkspace), ThemeUri);
}

/// <summary>A lookless mail workspace. Set StoragePath before loading the control.</summary>
public sealed partial class MailWorkspace : Control, IDisposable
{
    public static readonly DependencyProperty StoragePathProperty = DependencyProperty.Register(nameof(StoragePath), typeof(string),
        typeof(MailWorkspace), new PropertyMetadata(null));
    private static readonly DependencyPropertyKey TemplateStateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState), typeof(object),
        typeof(MailWorkspace), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStateKey.DependencyProperty;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly MailView _view;
    private Task? _initialize;
    private FrameworkElement? _surface;
    private TextBox? _search;
    private bool _disposed;

    static MailWorkspace() => DefaultStyleKeyProperty.OverrideMetadata(typeof(MailWorkspace), new FrameworkPropertyMetadata(typeof(MailWorkspace)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(ProtectionTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MigrationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MigrationRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RuleTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RuleRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MailView))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FolderRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(MessageRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AttachmentRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(RecipientRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(AccountRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(OutboxRow))]
    public MailWorkspace()
    {
        _view = new(this);
        IsVisibleChanged += (_, _) => { if (!IsVisible) _view.Protection.Clear(); };
        SetValue(TemplateStateKey, _view);
        PreviewKeyDown += MailKeys;
        SizeChanged += OnMailboxSize;
        PreviewKeyDown += RulesKey;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string? StoragePath { get => GetValue(StoragePathProperty) as string; set => SetValue(StoragePathProperty, value); }
    public object? TemplateState => GetValue(TemplateStateProperty);

    public override void OnApplyTemplate()
    {
        if (_surface is not null) _surface.ClearValue(DataContextProperty);
        if (_search is not null) _search.KeyDown -= SearchKey;
        DetachRules();
        DetachProtection();
        DetachMigration();
        DetachDelegation();
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_EditorSurface") as FrameworkElement;
        _search = GetTemplateChild("PART_MailSearch") as TextBox;
        if (_surface is not null) _surface.DataContext = TemplateState;
        if (_search is not null) _search.KeyDown += SearchKey;
        AttachRules();
        AttachProtection();
        AttachMigration();
        AttachDelegation();
        _view.ResizeMailbox(ActualWidth);
    }

    public async Task ImportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        await ReadyAsync(linked.Token);
        if (_view.Protection.IsOpen) throw new InvalidOperationException("请先关闭 S/MIME 面板。");
        if (_view.Delegating) throw new InvalidOperationException("请先退出共享与委派，再导入本地文件。");
        if (Path.GetExtension(path).ToLowerInvariant() is ".msg" or ".mbox" or ".mbx" or ".pst")
            await _view.PreviewMigrationAsync([Path.GetFullPath(path)]);
        else await _view.ImportAsync(Path.GetFullPath(path), linked.Token);
    }

    public Task FlushAsync(CancellationToken cancellationToken = default) => _view.FlushAsync(cancellationToken);

    public async Task<bool> OpenMessageAsync(string messageId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        await ReadyAsync(linked.Token);
        if (_view.Migration.Busy) throw new InvalidOperationException("请等待当前归档迁移结束。");
        if (_view.Protection.IsOpen) throw new InvalidOperationException("请先关闭 S/MIME 面板。");
        if (_view.Delegating) throw new InvalidOperationException("请先退出共享与委派，再打开本地邮件。");
        bool found = await _view.RevealMessageAsync(messageId, linked.Token);
        if (found) _view.Migration.Close();
        return found;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PreviewKeyDown -= MailKeys;
        SizeChanged -= OnMailboxSize;
        PreviewKeyDown -= RulesKey;
        DetachRules();
        DetachProtection();
        DetachMigration();
        DetachDelegation();
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        if (_search is not null) _search.KeyDown -= SearchKey;
        if (_surface is not null) _surface.ClearValue(DataContextProperty);
        _view.StopTimer();
        _view.ForgetCredentials();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        await ReadyAsync(_lifetime.Token);
        await _view.RefreshTaskLinkAsync(_lifetime.Token);
    });
    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _view.Protection.Clear();
        if (_view.Delegating)
        {
            _delegation?.Disconnect();
            _view.ShowDelegation(false);
        }
        _view.StopTimer();
        _ = RunAsync(() => FlushAsync(_lifetime.Token));
    }
    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !_view.SearchCommand.CanExecute(null)) return;
        _view.SearchCommand.Execute(null);
        e.Handled = true;
    }

    private Task ReadyAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(StoragePath)) throw new InvalidOperationException("尚未配置本地邮箱目录。");
        return (_initialize ??= InitializeAsync(StoragePath)).WaitAsync(token);
    }

    private async Task InitializeAsync(string path)
    {
        var session = await MailSdk.OpenWorkspaceAsync(path, _lifetime.Token);
        await _view.InitializeAsync(session, _lifetime.Token);
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_disposed) return;
        try { await operation(); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            KeyNotFoundException or InvalidDataException)
        {
            if (!_disposed) _view.Report(error.Message);
        }
    }

    private async Task<bool> SaveFileAsync(string title, string name, string filter, Func<Stream, Task> write)
    {
        if (Window.GetWindow(this) is not { } window) return false;
        var extension = Path.GetExtension(name).TrimStart('.');
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = title,
            Filter = filter,
            DefaultExt = extension is { Length: > 0 and <= 16 } && extension.All(char.IsLetterOrDigit) ? extension : ""
        };
        if (dialog.ShowDialog(window) != true) return false;
        string target = dialog.FileName;
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, ".jalium-mail-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, useAsync: true))
                await write(output);
            File.Move(temporary, target, overwrite: true);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task PickImportAsync()
    {
        if (Window.GetWindow(this) is not { } window) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "导入邮件", Filter = "EML 邮件|*.eml" };
        if (dialog.ShowDialog(window) == true) await ImportFileAsync(dialog.FileName, _lifetime.Token);
    }
}
