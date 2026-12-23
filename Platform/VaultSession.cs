using System;
using Microsoft.UI.Dispatching;
using SmartPhoto.Core.Vault;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Platform;

/// <summary>
/// 私密相册这次运行的状态（docs/design/private-album.md 1 第 6 条）：解锁着的保险库、自动上锁。
/// 上锁：手动、最小化、闲置 5 分钟、关窗口。正在移进 / 移出时不锁，等做完再锁。
/// 只在 UI 线程用。
/// </summary>
public sealed partial class VaultSession
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    private readonly DispatcherQueueTimer _idleTimer;
    private DateTime _lastActivity = DateTime.UtcNow;
    private int _busy;
    private bool _lockPending;

    public VaultSession(DispatcherQueue dispatcher)
    {
        _idleTimer = dispatcher.CreateTimer();
        _idleTimer.Interval = TimeSpan.FromSeconds(15);
        _idleTimer.Tick += (_, _) =>
        {            if (IsUnlocked && DateTime.UtcNow - _lastActivity > IdleTimeout) Lock();
        };
    }

    public string Root => AppSettings.VaultRoot;

    public bool Exists => PhotoVault.Exists(Root);

    public PhotoVault? Vault { get; private set; }

    public bool IsUnlocked => Vault is { IsLocked: false };

    /// <summary>解锁 / 上锁 / 新建了保险库。</summary>
    public event EventHandler? StateChanged;

    /// <summary>保险库里的照片变了（移进 / 移出 / 删除）。</summary>
    public event EventHandler? ItemsChanged;

    public void SetUnlocked(PhotoVault vault)
    {
        if (!ReferenceEquals(Vault, vault)) Vault?.Lock();
        Vault = vault;
        _lockPending = false;
        Touch();
        _idleTimer.Start();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>有操作（鼠标、键盘）：重新计算闲置时间。</summary>
    public void Touch() => _lastActivity = DateTime.UtcNow;

    /// <summary>上锁：清掉内存里的数据密钥；界面收到 StateChanged 后清掉解密出来的图。正在移动时等它做完再锁。</summary>
    public void Lock()
    {
        if (Vault is null) return;
        if (_busy > 0) { _lockPending = true; return; }
        Vault.Lock();
        Vault = null;
        _idleTimer.Stop();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>移进 / 移出期间：不自动上锁，也不算闲置。</summary>
    public IDisposable BeginBusy()
    {
        _busy++;
        return new BusyScope(this);
    }

    public void RaiseItemsChanged() => ItemsChanged?.Invoke(this, EventArgs.Empty);

    private sealed partial class BusyScope(VaultSession owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner._busy--;
            owner.Touch();
            if (owner._busy == 0 && owner._lockPending) owner.Lock();
        }
    }
}
