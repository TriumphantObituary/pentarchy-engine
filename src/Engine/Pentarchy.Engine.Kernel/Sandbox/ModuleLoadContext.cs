using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace Pentarchy.Engine.Kernel.Sandbox;

/// <summary>
/// Collectible AssemblyLoadContext for Level 5 modules.
/// Loads module assemblies from memory streams (avoiding file locks for hot-reload)
/// while delegating shared contract assemblies (Pentarchy.Engine.Abstractions) to Default.
/// </summary>
public sealed class ModuleLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public ModuleLoadContext(string moduleAssemblyPath)
        : base(name: Path.GetFileNameWithoutExtension(moduleAssemblyPath), isCollectible: true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleAssemblyPath);
        _resolver = new AssemblyDependencyResolver(moduleAssemblyPath);
    }

    public Assembly LoadModuleFromBytes(string assemblyPath)
    {
        byte[] bytes = File.ReadAllBytes(assemblyPath);
        using var stream = new MemoryStream(bytes, writable: false);
        return LoadFromStream(stream);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Share the Level 4 <-> Level 5 contract assembly with the host Default context
        if (string.Equals(assemblyName.Name, "Pentarchy.Engine.Abstractions", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (resolvedPath != null && File.Exists(resolvedPath))
        {
            byte[] bytes = File.ReadAllBytes(resolvedPath);
            using var stream = new MemoryStream(bytes, writable: false);
            return LoadFromStream(stream);
        }

        return null;
    }
}
