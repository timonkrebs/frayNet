using System.Collections.Concurrent;
using Fray.Core.Operations;

namespace Fray.Interception;

/// <summary>
/// Replacements for the methods of <see cref="ConcurrentDictionary{TKey,TValue}"/> that
/// run code of the test, used by the IL rewriter. .NET holds no lock meanwhile, so other
/// threads can change the dictionary before the result is stored. All other methods are a
/// single step (see <see cref="CollectionHooks"/>).
/// </summary>
[Replaces(typeof(ConcurrentDictionary<,>))]
public static class ControlledConcurrentDictionary
{
    public static TValue GetOrAdd<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key,
        Func<TKey, TValue> valueFactory) where TKey : notnull =>
        IsCallOfNet(valueFactory)
            ? dictionary.GetOrAdd(key, valueFactory)
            : GetOrAdd(dictionary, key, static (key, factory) => LibraryCode.Call(factory, key), valueFactory);

    public static TValue GetOrAdd<TKey, TValue, TArg>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key,
        Func<TKey, TArg, TValue> valueFactory, TArg factoryArgument)
        where TKey : notnull
#if NET9_0_OR_GREATER
        where TArg : allows ref struct
#endif
    {
        if (IsCallOfNet(valueFactory))
        {
            return dictionary.GetOrAdd(key, valueFactory, factoryArgument);
        }
        BeforeRead(dictionary, nameof(GetOrAdd));
        if (dictionary.TryGetValue(key, out var value))
        {
            return value;
        }
        value = LibraryCode.Call(valueFactory, key, factoryArgument);
        BeforeWrite(dictionary, nameof(GetOrAdd));
        return dictionary.GetOrAdd(key, value);
    }

    public static TValue AddOrUpdate<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key,
        TValue addValue, Func<TKey, TValue, TValue> updateValueFactory) where TKey : notnull =>
        IsCallOfNet(updateValueFactory)
            ? dictionary.AddOrUpdate(key, addValue, updateValueFactory)
            : AddOrUpdate(dictionary, key, static (_, values) => values.addValue,
                static (key, value, values) => LibraryCode.Call(values.updateValueFactory, key, value),
                (addValue, updateValueFactory));

    public static TValue AddOrUpdate<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key,
        Func<TKey, TValue> addValueFactory, Func<TKey, TValue, TValue> updateValueFactory) where TKey : notnull =>
        IsCallOfNet(addValueFactory, updateValueFactory)
            ? dictionary.AddOrUpdate(key, addValueFactory, updateValueFactory)
            : AddOrUpdate(dictionary, key, static (key, factories) => LibraryCode.Call(factories.addValueFactory, key),
                static (key, value, factories) => LibraryCode.Call(factories.updateValueFactory, key, value),
                (addValueFactory, updateValueFactory));

    public static TValue AddOrUpdate<TKey, TValue, TArg>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key,
        Func<TKey, TArg, TValue> addValueFactory, Func<TKey, TValue, TArg, TValue> updateValueFactory, TArg factoryArgument)
        where TKey : notnull
#if NET9_0_OR_GREATER
        where TArg : allows ref struct
#endif
    {
        if (IsCallOfNet(addValueFactory, updateValueFactory))
        {
            return dictionary.AddOrUpdate(key, addValueFactory, updateValueFactory, factoryArgument);
        }
        while (true)
        {
            BeforeRead(dictionary, nameof(AddOrUpdate));
            if (dictionary.TryGetValue(key, out var oldValue))
            {
                var newValue = LibraryCode.Call(updateValueFactory, key, oldValue, factoryArgument);
                BeforeWrite(dictionary, nameof(AddOrUpdate));
                if (dictionary.TryUpdate(key, newValue, oldValue))
                {
                    return newValue;
                }
            }
            else
            {
                var value = LibraryCode.Call(addValueFactory, key, factoryArgument);
                BeforeWrite(dictionary, nameof(AddOrUpdate));
                if (dictionary.TryAdd(key, value))
                {
                    return value;
                }
            }
        }
    }

    /// <summary>Whether there is nothing to control, or .NET is about to complain that a factory is null.</summary>
    private static bool IsCallOfNet(params Delegate?[] factories) =>
        !FrayRuntime.IsControlled || factories.Contains(null);

    private static void BeforeRead(object dictionary, string method) =>
        CollectionHooks.OnCall(dictionary, CollectionUse.Read, "." + method, isVirtual: false);

    private static void BeforeWrite(object dictionary, string method) =>
        CollectionHooks.OnCall(dictionary, CollectionUse.Write, "." + method, isVirtual: false);
}
