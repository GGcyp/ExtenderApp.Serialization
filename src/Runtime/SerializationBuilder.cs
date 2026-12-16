using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection;
using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

/// <summary>构建后注册快照与构建器分离。每次 Build 创建独立的格式化器缓存。</summary>
public sealed class SerializationBuilder
{
    private readonly Dictionary<Type, Func<object>> _formatters = [];
    private readonly Dictionary<Type, Type> _generics = [];
    private readonly Dictionary<Type, List<Func<object>>> _versions = [];
    private readonly Dictionary<Type, Action<SerializationContext>> _validate = [];
    private readonly Dictionary<int, Type> _knownTypes = [];
    private SerializationOptions _options = new();
    private Action<BinaryFormatterStore>? _legacyRead;

    public SerializationBuilder WithOptions(SerializationOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>只为 DeserializeLegacy 启用旧注册表，不更改 V2 的读写规则。</summary>
    public SerializationBuilder EnableLegacyRead(Action<BinaryFormatterStore>? configure = null)
    {
        _legacyRead = configure ?? (static _ => { });
        return this;
    }

    /// <summary>为 System.Type 值注册双向固定编号，读取时仅允许已知类型。</summary>
    public SerializationBuilder AddKnownType<T>(int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        if (_knownTypes.ContainsValue(typeof(T))) throw new ArgumentException("类型已注册。");
        _knownTypes.Add(id, typeof(T));
        return this;
    }

    public SerializationBuilder AddFormatter<T, TFormatter>() where TFormatter : IBinaryFormatter<T>, new()
        => AddFormatter<T>(static () => new TFormatter());

    public SerializationBuilder AddFormatter<T>(Func<IBinaryFormatter<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _formatters.Add(typeof(T), () => factory() ?? throw new InvalidOperationException("格式化器工厂返回空值。"));
        return this;
    }

    public SerializationBuilder AddGenericFormatter(Type definition, Type formatter)
    {
        if (!definition.IsGenericTypeDefinition || !formatter.IsGenericTypeDefinition ||
            formatter.IsAbstract || formatter.GetConstructor(Type.EmptyTypes) is null ||
            definition.GetGenericArguments().Length != formatter.GetGenericArguments().Length ||
            !formatter.GetInterfaces().Any(i => i.IsGenericType &&
                i.GetGenericTypeDefinition() == typeof(IBinaryFormatter<>) &&
                i.GetGenericArguments()[0] == definition.MakeGenericType(formatter.GetGenericArguments())))
            throw new ArgumentException("开放泛型与格式化器参数不匹配。");
        _generics.Add(definition, formatter);
        return this;
    }

    public SerializationBuilder AddVersionFormatter<T, TFormatter>() where TFormatter : IVersionFormatter<T>, new()
        => Register<T>(() => new TFormatter());

    public SerializationBuilder AddMigration<TOld, T>(int version, Func<TOld, T> migrate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentNullException.ThrowIfNull(migrate);
        return Register<T>(() => new Migration<TOld, T>(version, migrate));
    }

    private SerializationBuilder Register<T>(Func<object> factory)
    {
        if (!_versions.TryGetValue(typeof(T), out var entries))
        {
            _versions.Add(typeof(T), entries = []);
            _validate.Add(typeof(T), static context => context.Get<T>());
        }
        entries.Add(factory);
        return this;
    }

    public BinarySerialization Build()
    {
        if (_options.MaxDepth is < 1 or > 512 || _options.MaxCollectionCount < 0 ||
            _options.MaxPayloadBytes <= 0 || _options.MaxPayloadBytes > Array.MaxLength - Frame.Size)
            throw new ArgumentOutOfRangeException(nameof(SerializationOptions));

        var versions = _versions.ToFrozenDictionary(pair => pair.Key,
            pair => pair.Value.Select(factory => factory()).ToArray());
        var registrations = new Dictionary<Type, Func<object>>(_formatters);
        if (_knownTypes.Count > 0)
        {
            var known = new KnownTypeCodec(_knownTypes);
            registrations.Add(typeof(Type), () => known);
        }
        var context = new SerializationContext(_options, registrations.ToFrozenDictionary(),
            _generics.ToFrozenDictionary(), versions);

        // 在构建阶段验证所有显式版本和迁移，不预先展开嵌套类型。
        foreach (var validate in _validate.Values) validate(context);
        return new BinarySerialization(context, _legacyRead);
    }
}

internal sealed class SerializationContext(
    SerializationOptions options,
    FrozenDictionary<Type, Func<object>> formatters,
    FrozenDictionary<Type, Type> generics,
    FrozenDictionary<Type, object[]> versions)
{
    internal SerializationOptions Options { get; } = options;
    private readonly ConcurrentDictionary<Type, Lazy<object>> _cache = new();

    // 默认上下文永不改变。用户构建的上下文不共享该泛型缓存。
    internal static readonly SerializationContext Default = new(new(),
        FrozenDictionary<Type, Func<object>>.Empty, FrozenDictionary<Type, Type>.Empty,
        FrozenDictionary<Type, object[]>.Empty);

    private static class Cache<T>
    {
        internal static readonly Lazy<VersionPlan<T>> Plan = new(Default.Create<T>);
    }

    public VersionPlan<T> Get<T>()
    {
        if (ReferenceEquals(this, Default)) return Cache<T>.Plan.Value;
        return (VersionPlan<T>)_cache.GetOrAdd(typeof(T),
            static (_, context) => new Lazy<object>(() => context.Create<T>()), this).Value;
    }

    internal bool HasOverride(Type type) => formatters.ContainsKey(type) || versions.ContainsKey(type) ||
        (type.IsGenericType && generics.ContainsKey(type.GetGenericTypeDefinition()));

    private VersionPlan<T> Create<T>()
    {
        var type = typeof(T);
        IBinaryFormatter<T>? body = null;
        if (formatters.TryGetValue(type, out var factory))
            body = (IBinaryFormatter<T>)factory();
        else if (type.IsGenericType && generics.TryGetValue(type.GetGenericTypeDefinition(), out var generic))
            body = (IBinaryFormatter<T>)Activator.CreateInstance(generic.MakeGenericType(type.GenericTypeArguments))!;

        return new VersionPlan<T>(this, body, versions.GetValueOrDefault(type) ?? [],
            type.GetCustomAttribute<BinaryObjectAttribute>());
    }
}
