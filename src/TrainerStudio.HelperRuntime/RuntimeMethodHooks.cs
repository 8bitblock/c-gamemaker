using System;
using System.Reflection;

namespace TrainerStudio.HelperRuntime;

/// <summary>Provider-owned callbacks after an exact game method. Registration must be atomic.</summary>
public interface IRuntimeMethodHooks
{
    void Register(string key, MethodInfo method, Action<object?> callback);
    void Remove(string key);
}
