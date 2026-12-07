using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace TrainerStudio.HelperRuntime.UnityMonoAttach;

internal static class Lifetime
{
    [MethodImpl(MethodImplOptions.InternalCall)]
    private static extern void StopDispatch();

    // Unity still has its window after it tears down the scripting runtime.
    // Subscribe while our native loader and the AppDomain owning its cached method are both alive.
    internal static void Register()
    {
        AppDomain.CurrentDomain.DomainUnload += OnDomainExit;
        AppDomain.CurrentDomain.ProcessExit += OnDomainExit;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string name = assembly.GetName().Name;
            if (name != "UnityEngine.CoreModule" && name != "UnityEngine") continue;
            var quitting = assembly.GetType("UnityEngine.Application", false)?.GetEvent("quitting", BindingFlags.Public | BindingFlags.Static);
            if (quitting?.EventHandlerType != typeof(Action)) continue;
            quitting.AddEventHandler(null, (Action)StopDispatch);
            break;
        }
    }

    private static void OnDomainExit(object sender, EventArgs args) => StopDispatch();
}
