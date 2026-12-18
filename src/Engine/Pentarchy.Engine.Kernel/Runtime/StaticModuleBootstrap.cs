using System;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Sandbox;

namespace Pentarchy.Engine.Kernel.Runtime;

/// <summary>
/// Static, reflection-free module registration helper for locked-in single-file
/// and NativeAOT releases where the module set is fixed at build time.
/// </summary>
public static class StaticModuleBootstrap
{
    public static int RegisterModules(SimulationKernel kernel, params IPentarchyModule[] modules)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(modules);

        for (int i = 0; i < modules.Length; i++)
        {
            IPentarchyModule module = modules[i] ?? throw new ArgumentNullException(nameof(modules), $"Module at index {i} is null.");
            kernel.Quotas.RegisterModule(module.Manifest);
            kernel.Intents.RegisterModule(module);
        }

        return modules.Length;
    }

    public static int RegisterDataPacks(SimulationKernel kernel, params string[] jsonPacks)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(jsonPacks);

        for (int i = 0; i < jsonPacks.Length; i++)
        {
            DataPackModule pack = DataPackModule.FromJson(jsonPacks[i]);
            kernel.Quotas.RegisterModule(pack.Manifest);
            kernel.Intents.RegisterModule(pack);
        }

        return jsonPacks.Length;
    }
}
