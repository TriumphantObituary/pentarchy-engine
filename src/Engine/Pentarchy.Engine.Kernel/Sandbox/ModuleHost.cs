using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Runtime;

namespace Pentarchy.Engine.Kernel.Sandbox;

/// <summary>
/// Manages loading, hot-reloading, and collectible unloading of Level 5 module assemblies
/// without pinning module types or delegates in Level 3 or Level 4.
/// </summary>
public sealed class ModuleHost : IDisposable
{
    private readonly SimulationKernel _kernel;
    private readonly ModuleQuotaTracker _quotaTracker;
    private readonly Dictionary<string, ModuleLoadContext> _loadedContexts = new(StringComparer.Ordinal);
    private bool _disposed;

    public ModuleQuotaTracker Quotas => _quotaTracker;
    public int LoadedModuleCount => _loadedContexts.Count;

    public ModuleHost(SimulationKernel kernel, ModuleQuotaTracker? quotaTracker = null)
    {
        _kernel = kernel ?? throw new ArgumentNullException(nameof(kernel));
        _quotaTracker = quotaTracker ?? kernel.Quotas;
    }

    /// <summary>
    /// Loads all IPentarchyModule implementations from an assembly into a collectible ModuleLoadContext
    /// and registers them with the SimulationKernel.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IReadOnlyList<ModuleManifest> LoadModuleAssembly(string assemblyPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string fullPath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Module assembly not found: {fullPath}", fullPath);
        }

        var alc = new ModuleLoadContext(fullPath);
        var manifests = new List<ModuleManifest>();

        try
        {
            Assembly asm = alc.LoadModuleFromBytes(fullPath);
            Type moduleInterface = typeof(IPentarchyModule);

            foreach (Type type in asm.GetTypes())
            {
                if (type.IsAbstract || type.IsInterface || !moduleInterface.IsAssignableFrom(type))
                {
                    continue;
                }

                if (Activator.CreateInstance(type) is IPentarchyModule module)
                {
                    ModuleManifest manifest = module.Manifest;
                    if (_loadedContexts.ContainsKey(manifest.ModuleId))
                    {
                        throw new InvalidOperationException($"Module '{manifest.ModuleId}' is already loaded.");
                    }

                    if (manifest.DependsOn != null)
                    {
                        for (int d = 0; d < manifest.DependsOn.Length; d++)
                        {
                            string depId = manifest.DependsOn[d];
                            if (!_loadedContexts.ContainsKey(depId))
                            {
                                throw new InvalidOperationException(
                                    $"Module '{manifest.ModuleId}' requires missing dependency '{depId}'.");
                            }
                        }
                    }

                    _quotaTracker.RegisterModule(manifest);
                    _kernel.Intents.RegisterModule(module);
                    _loadedContexts[manifest.ModuleId] = alc;
                    manifests.Add(manifest);
                }
            }

            if (manifests.Count == 0)
            {
                alc.Unload();
                throw new InvalidOperationException($"No IPentarchyModule implementations found in '{fullPath}'.");
            }

            return manifests;
        }
        catch
        {
            foreach (ModuleManifest m in manifests)
            {
                _kernel.UnregisterModule(m.ModuleId);
                _quotaTracker.ClearModule(m.ModuleId);
                _loadedContexts.Remove(m.ModuleId);
            }

            alc.Unload();
            throw;
        }
    }

    /// <summary>
    /// Purges all registered handlers and quotas for a module and initiates collectible ALC unloading.
    /// Returns a WeakReference to the AssemblyLoadContext for zero-pinning verification.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference? UnloadModule(string moduleId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(moduleId) || !_loadedContexts.TryGetValue(moduleId, out ModuleLoadContext? alc))
        {
            return null;
        }

        // Unregister every module sharing this ALC (if multiple modules were in one DLL)
        var idsToRemove = new List<string>();
        foreach (var kvp in _loadedContexts)
        {
            if (ReferenceEquals(kvp.Value, alc))
            {
                idsToRemove.Add(kvp.Key);
            }
        }

        for (int i = 0; i < idsToRemove.Count; i++)
        {
            string id = idsToRemove[i];
            _kernel.UnregisterModule(id);
            _quotaTracker.ClearModule(id);
            _loadedContexts.Remove(id);
        }

        var weakRef = new WeakReference(alc, trackResurrection: true);
        alc.Unload();
        return weakRef;
    }

    /// <summary>
    /// Hot-reloads a module from disk while preserving all existing Level 3 world state.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public WeakReference? ReloadModule(string moduleId, string assemblyPath, out IReadOnlyList<ModuleManifest> newManifests)
    {
        WeakReference? oldAlcRef = UnloadModule(moduleId);
        newManifests = LoadModuleAssembly(assemblyPath);
        return oldAlcRef;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var keys = new List<string>(_loadedContexts.Keys);
        for (int i = 0; i < keys.Count; i++)
        {
            if (_loadedContexts.TryGetValue(keys[i], out ModuleLoadContext? alc))
            {
                _kernel.UnregisterModule(keys[i]);
                _quotaTracker.ClearModule(keys[i]);
                _loadedContexts.Remove(keys[i]);
                alc.Unload();
            }
        }
    }
}
