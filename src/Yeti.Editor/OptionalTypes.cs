using System.Linq.Expressions;
using System.Reflection;

namespace Yeti.Editor;

/// <summary>
/// Reaching engine packages the editor doesn't reference (physics, navigation), found at run time by type name as
/// <see cref="JointDebugDraw"/> and the network check do. Bindings are made once (compiled expressions, bound
/// delegates), so per-frame reads don't use reflection or box.
/// </summary>
internal static class OptionalTypes
{
    /// <summary>A type by assembly-qualified name, or null when its package isn't loaded.</summary>
    public static Type? Find(string assemblyQualifiedName) => Type.GetType(assemblyQualifiedName, throwOnError: false);

    /// <summary>The app's resource of <paramref name="type"/>, or null.</summary>
    public static object? Resource(Resources resources, Type type)
    {
        var contains = typeof(Resources).GetMethods().First(m => m.Name == nameof(Resources.Contains) && m.IsGenericMethod).MakeGenericMethod(type);
        if (!(bool)contains.Invoke(resources, null)!) return null;
        return typeof(Resources).GetMethod(nameof(Resources.Get))!.MakeGenericMethod(type).Invoke(resources, null);
    }

    /// <summary>
    /// A compiled copy from <typeparamref name="TIn"/> to the editor's mirror struct <typeparamref name="TOut"/>: each
    /// public field of the mirror takes the source's public field or property of the same name and type (an enum also
    /// goes into an <c>int</c>). Fields the source lacks stay default (<see cref="MissingFields"/> lists them for tests).
    /// </summary>
    public static Func<TIn, TOut> Copier<TIn, TOut>() where TOut : struct
    {
        var input = Expression.Parameter(typeof(TIn), "x");
        var bindings = new List<MemberBinding>();
        foreach (var field in typeof(TOut).GetFields(BindingFlags.Public | BindingFlags.Instance))
            if (Source(typeof(TIn), field) is { } source) bindings.Add(Expression.Bind(field, Convert(Expression.MakeMemberAccess(input, source), field.FieldType)));
        return Expression.Lambda<Func<TIn, TOut>>(Expression.MemberInit(Expression.New(typeof(TOut)), bindings), input).Compile();
    }

    /// <summary>The mirror's fields that <paramref name="source"/> has no matching member for.</summary>
    public static List<string> MissingFields(Type source, Type mirror)
    {
        var missing = new List<string>();
        foreach (var field in mirror.GetFields(BindingFlags.Public | BindingFlags.Instance))
            if (Source(source, field) == null) missing.Add(field.Name);
        return missing;
    }

    private static MemberInfo? Source(Type type, FieldInfo target)
    {
        MemberInfo? member = type.GetField(target.Name, BindingFlags.Public | BindingFlags.Instance);
        var memberType = (member as FieldInfo)?.FieldType;
        if (member == null && type.GetProperty(target.Name, BindingFlags.Public | BindingFlags.Instance) is { CanRead: true } p)
        {
            member = p;
            memberType = p.PropertyType;
        }
        if (member == null) return null;
        return memberType == target.FieldType || (memberType!.IsEnum && target.FieldType == typeof(int)) ? member : null;
    }

    private static Expression Convert(Expression value, Type to) => value.Type == to ? value : Expression.Convert(value, to);
}

/// <summary>A property getter that returns a span (bound to its instance with <see cref="Delegate.CreateDelegate(Type, object, MethodInfo)"/>).</summary>
internal delegate ReadOnlySpan<T> SpanGetter<T>();
