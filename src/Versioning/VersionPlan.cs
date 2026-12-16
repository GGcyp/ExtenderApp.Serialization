using ExtenderApp.Serialization.Contracts;

namespace ExtenderApp.Serialization;

internal interface IMigration<T>
{
    int Version { get; }
    T Read(ref BinaryReader reader);
}

internal sealed class Migration<TOld, T>(int version, Func<TOld, T> migrate) : IMigration<T>
{
    public int Version => version;
    public T Read(ref BinaryReader reader) => migrate(reader.ReadBody<TOld>());
}

/// <summary>将协议版本和模型版本分离。决不猜测最接近的结构。</summary>
internal sealed class VersionPlan<T>
{
    private readonly IVersionFormatter<T>[] _versions;
    private readonly Dictionary<int, IMigration<T>> _migrations = [];
    private readonly int _current;
    internal IBinaryFormatter<T> Body { get; }
    internal bool UsesBuiltin { get; }
    internal bool Independent { get; }
    internal int Current => _current;

    internal bool CanRead(int version) => version > 0 &&
        (Resolve(version, false) is not null || _migrations.ContainsKey(version));

    internal bool CanWrite(int version) => version > 0 && Resolve(version, true) is not null;

    internal VersionPlan(SerializationContext context, IBinaryFormatter<T>? body, object[] entries, BinaryObjectAttribute? contract)
    {
        _versions = entries.OfType<IVersionFormatter<T>>().OrderByDescending(f => f.Version).ToArray();
        HashSet<int> ids = [];
        foreach (var f in _versions)
        {
            if (f.Version <= 0 || !ids.Add(f.Version))
                throw new InvalidOperationException($"{typeof(T)} 存在重复或无效版本 {f.Version}。");
        }

        _current = contract?.Version ?? 0;
        if (_current < 0) throw new InvalidOperationException("结构版本不能为负数。");
        if (_versions.Length != 0)
        {
            if (body is not null || (_current != 0 && _current != _versions[0].Version))
                throw new InvalidOperationException($"{typeof(T)} 的版本注册与默认格式化器或声明版本冲突。");
            _current = _versions[0].Version;
            body = _versions[0];
        }
        foreach (var migration in entries.OfType<IMigration<T>>())
        {
            if (migration.Version >= _current || ids.Contains(migration.Version) ||
                !_migrations.TryAdd(migration.Version, migration))
                throw new InvalidOperationException($"{typeof(T)} 迁移来源 {migration.Version} 必须唯一且早于当前版本。");
        }
        Independent = contract?.Independent == true || _versions.Length != 0;
        if (Independent && _current == 0) throw new InvalidOperationException("独立版本对象需要正版本号。");
        UsesBuiltin = body is null;
        Body = body ?? Builtins.Create<T>(context);
    }

    private IBinaryFormatter<T>? Resolve(int version, bool write)
    {
        if (_versions.Length == 0) return version == _current ? Body : null;
        IVersionFormatter<T>? selected = null;
        foreach (var f in _versions)
        {
            if (f.Version != version) continue;
            if (write ? f.CanWrite(version) : f.CanRead(version)) return f;
        }
        foreach (var f in _versions)
        {
            if (!(write ? f.CanWrite(version) : f.CanRead(version))) continue;
            if (selected is not null)
                throw new InvalidOperationException($"{typeof(T)} 有多个格式化器兼容版本 {version}。");
            selected = f;
        }
        return selected;
    }

    internal void Write(ref BinaryWriter writer, T value, int? target)
    {
        int v = target ?? _current;
        if (target is <= 0 || (_current == 0 && target.HasValue))
            throw new UnsupportedVersionException($"{typeof(T)} 无法指定版本 {target}。");
        if (_current == 0) { writer.WriteBody(Body, value); return; }
        var formatter = Resolve(v, true) ??
            throw new UnsupportedVersionException($"{typeof(T)} 不支持写入版本 {v}。");
        writer.WriteVersion(v);
        int previous = writer.Version;
        writer.Version = v;
        try { writer.WriteBody(formatter, value); }
        finally { writer.Version = previous; }
    }

    internal T Read(ref BinaryReader reader)
    {
        if (_current == 0) return reader.ReadBody(Body);
        int v = reader.ReadVersion();
        int previous = reader.Version;
        reader.Version = v;
        try
        {
            var formatter = Resolve(v, false);
            if (formatter is not null) return reader.ReadBody(formatter);
            if (_migrations.TryGetValue(v, out var migration)) return migration.Read(ref reader);
            throw new UnsupportedVersionException($"{typeof(T)} 不支持读取版本 {v}。");
        }
        finally { reader.Version = previous; }
    }
}
