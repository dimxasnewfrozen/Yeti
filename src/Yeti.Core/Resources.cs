using System.Diagnostics.CodeAnalysis;

namespace Yeti;

/// <summary>Singletons shared by plugins and systems, keyed by type.</summary>
public sealed class Resources
{
    private readonly Dictionary<Type, object> _items = new();

    /// <summary>Adds or replaces a resource.</summary>
    public T Insert<T>(T value) where T : class
    {
        _items[typeof(T)] = value;
        return value;
    }

    /// <summary>Gets a resource, throwing if it is missing.</summary>
    public T Get<T>() where T : class =>
        TryGet<T>(out var value)
            ? value
            : throw new KeyNotFoundException($"Resource {typeof(T).Name} is not registered. Is its plugin added?");

    /// <summary>Gets a resource if present.</summary>
    public bool TryGet<T>([NotNullWhen(true)] out T? value) where T : class
    {
        if (_items.TryGetValue(typeof(T), out var obj))
        {
            value = (T)obj;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>Gets a resource, creating it with <paramref name="factory"/> if missing.</summary>
    public T GetOrInsert<T>(Func<T> factory) where T : class =>
        TryGet<T>(out var value) ? value : Insert(factory());

    /// <summary>Whether a resource of type <typeparamref name="T"/> exists.</summary>
    public bool Contains<T>() where T : class => _items.ContainsKey(typeof(T));
}
