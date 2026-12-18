using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace Pentarchy.Engine.Kernel.Sandbox;

/// <summary>
/// Watches a modules directory for rebuilt .dll files and queues them for safe,
/// frame-boundary hot-reloading through ModuleHost.
/// </summary>
public sealed class ModuleHotReloadWatcher : IDisposable
{
    private readonly ModuleHost _host;
    private readonly FileSystemWatcher _watcher;
    private readonly ConcurrentDictionary<string, long> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _assemblyToModuleId = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _debounceTicks;
    private bool _disposed;

    public int PendingCount => _pendingPaths.Count;

    public ModuleHotReloadWatcher(ModuleHost host, string watchDirectory, int debounceMilliseconds = 150)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentException.ThrowIfNullOrWhiteSpace(watchDirectory);

        if (!Directory.Exists(watchDirectory))
        {
            Directory.CreateDirectory(watchDirectory);
        }

        _debounceTicks = TimeSpan.FromMilliseconds(Math.Max(0, debounceMilliseconds)).Ticks;
        _watcher = new FileSystemWatcher(watchDirectory, "*.dll")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.FileName,
            IncludeSubdirectories = true,
            EnableRaisingEvents = true
        };

        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileEvent;
    }

    /// <summary>
    /// Associates an assembly file path with its loaded ModuleId so changes trigger ReloadModule.
    /// </summary>
    public void TrackModulePath(string assemblyPath, string moduleId)
    {
        _assemblyToModuleId[Path.GetFullPath(assemblyPath)] = moduleId;
    }

    /// <summary>
    /// Enqueues an assembly path manually (useful for deterministic testing or explicit triggers).
    /// </summary>
    public void QueueReload(string assemblyPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pendingPaths[Path.GetFullPath(assemblyPath)] = DateTime.UtcNow.Ticks - _debounceTicks;
    }

    /// <summary>
    /// Processes any debounced assembly reloads at a safe frame boundary. Returns count reloaded.
    /// </summary>
    public int ProcessPendingReloads()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long nowTicks = DateTime.UtcNow.Ticks;
        int reloaded = 0;

        foreach (var kvp in _pendingPaths)
        {
            if (nowTicks - kvp.Value < _debounceTicks)
            {
                continue;
            }

            if (!_pendingPaths.TryRemove(kvp.Key, out _))
            {
                continue;
            }

            if (!File.Exists(kvp.Key))
            {
                continue;
            }

            if (_assemblyToModuleId.TryGetValue(kvp.Key, out string? moduleId))
            {
                _ = _host.ReloadModule(moduleId, kvp.Key, out var manifests);
                if (manifests.Count > 0)
                {
                    _assemblyToModuleId[kvp.Key] = manifests[0].ModuleId;
                }
                reloaded++;
            }
            else
            {
                var manifests = _host.LoadModuleAssembly(kvp.Key);
                if (manifests.Count > 0)
                {
                    _assemblyToModuleId[kvp.Key] = manifests[0].ModuleId;
                }
                reloaded++;
            }
        }

        return reloaded;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (!_disposed && !string.IsNullOrEmpty(e.FullPath))
        {
            _pendingPaths[Path.GetFullPath(e.FullPath)] = DateTime.UtcNow.Ticks;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watcher.EnableRaisingEvents = false;
        _watcher.Changed -= OnFileEvent;
        _watcher.Created -= OnFileEvent;
        _watcher.Renamed -= OnFileEvent;
        _watcher.Dispose();
    }
}
