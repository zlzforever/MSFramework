using System;
using System.Buffers;
using System.IO;
using System.IO.Hashing;
using MicroserviceFramework.Common;
using MicroserviceFramework.Serialization;
using MicroserviceFramework.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MicroserviceFramework.Ef.Extensions;

/// <summary>
/// JSON 属性映射扩展：将复杂属性（集合、对象等）序列化为 JSON 列存储，
/// 并配置变更追踪所需的深拷贝快照与序列化等值比较。
/// </summary>
public static class JsonPropertyBuilderExtensions
{
    /// <param name="builder">属性构建器</param>
    /// <typeparam name="TProperty">属性类型</typeparam>
    extension<TProperty>(PropertyBuilder<TProperty> builder) where TProperty : class
    {
        /// <summary>
        /// 将属性配置为 JSON 列存储，按运行时类型序列化，按属性声明类型反序列化。
        /// </summary>
        /// <remarks>
        /// 设计决策（勿在后续 review 中重复提出）：默认值 <see cref="JsonDataType.JSONB"/>
        /// 是有意保持的——SQL Server / MySQL 不存在 JSONB 列类型，使用默认值生成迁移时
        /// 会直接在建表阶段报列类型非法。这是可接受的失败形态：用户主动创建迁移即可看到错误，
        /// 按数据库显式传入 <see cref="JsonDataType.JSON"/>（样例实体配置均如此）即可修正，
        /// 框架不为各 provider 做隐式默认值推断（隐式推断反而让列类型决策不可见）。
        /// </remarks>
        /// <param name="databaseType">数据库 JSON 类型，默认 JSONB</param>
        /// <returns>属性构建器</returns>
        public PropertyBuilder<TProperty> UseJson(JsonDataType databaseType = JsonDataType.JSONB)
        {
            return builder.UseJson(typeof(TProperty), databaseType);
        }

        /// <summary>
        /// 将属性配置为 JSON 列存储，支持指定运行时类型以处理接口/抽象类型属性。
        /// </summary>
        /// <param name="fieldType">JSON 字段的数据类型。比如属性是 IReadOnlyList，其 field 可能定义为 HashSet——
        /// 反序列化成 fieldType 后强制转换回 TProperty；<b>必须</b>可赋值给属性类型，否则抛出</param>
        /// <param name="databaseType">数据库 JSON 类型，默认 JSONB</param>
        /// <returns>属性构建器</returns>
        /// <exception cref="ArgumentException">fieldType 不可赋值给属性类型
        /// （反序列化后的实例无法强转回 TProperty）时抛出</exception>
        /// <remarks>
        /// 变更追踪按序列化结果比较，字典的输出顺序也参与比较；快照统一通过 JSON 深拷贝创建。
        /// </remarks>
        public PropertyBuilder<TProperty> UseJson(Type fieldType,
            JsonDataType databaseType = JsonDataType.JSONB)
        {
            Check.NotNull(fieldType, nameof(fieldType));

            if (!typeof(TProperty).IsAssignableFrom(fieldType))
            {
                throw new ArgumentException(
                    $"fieldType {fieldType} 不可赋值给属性类型 {typeof(TProperty)}——" +
                    "UseJson(fieldType) 用于接口/抽象属性指定运行时具体类型，" +
                    "反序列化后的实例必须能强转回属性类型", nameof(fieldType));
            }

            builder
                .UsePropertyAccessMode(PropertyAccessMode.PreferField)
                .HasColumnType(databaseType == JsonDataType.JSON ? "JSON" : "JSONB")
                .HasConversion(
                    // 与流式比较和快照一致，避免按接口或基类序列化时遗漏实现类的属性。
                    x => Defaults.JsonSerializer.Serialize<object>(x),
                    x => Deserialize<TProperty>(x, fieldType));

            // 设置模型属性元数据上的 ValueComparer（builder.Metadata 与 HasConversion 返回的构建器指向同一份属性元数据）。
            // 注意与 SetProviderValueComparer 的区别：模型 ValueComparer 服务于变更追踪
            // （快照、新旧值等值比较），决定"属性是否变化、是否生成 UPDATE"；
            // Provider ValueComparer 服务于数据库提供程序层的值比较（如查询等值判断）。
            // 若只设置 ProviderComparer，可变对象（集合/字典）的新旧值对比可能永远"相等"、变更丢失。
            builder.Metadata.SetValueComparer(CreateValueComparer<TProperty>(fieldType));
            return builder;
        }
    }

    private static TProperty Deserialize<TProperty>(string json, Type fieldType)
    {
        var result = Defaults.JsonSerializer.Deserialize(json, fieldType);
        return result == null ? default : (TProperty)result;
    }

    // EF 直接比较当前值与快照；哈希相同不能证明相等，也不能按对象引用缓存可变集合的 JSON。
    private static ValueComparer<TProperty> CreateValueComparer<TProperty>(
        Type fieldType)
        where TProperty : class
    {
        return new ValueComparer<TProperty>
        (
            (left, right) => ContentEquals(left, right),
            instance => ComputeHashCode(instance),
            instance => CreateSnapshot(instance, fieldType)
        );
    }

    private static bool ContentEquals<TProperty>(TProperty left, TProperty right) where TProperty : class
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        var serializer = Defaults.JsonSerializer;
        if (serializer is not IUtf8JsonSerializer)
        {
            return serializer.Serialize<object>(left) == serializer.Serialize<object>(right);
        }

        using var stream = new PooledJsonStream();
        serializer.Serialize<object>(stream, left);
        stream.BeginComparison();
        try
        {
            serializer.Serialize<object>(stream, right);
            return stream.IsMatch;
        }
        catch (JsonMismatchException)
        {
            return false;
        }
    }

    private static int ComputeHashCode<TProperty>(TProperty instance) where TProperty : class
    {
        if (instance is null)
        {
            return 0;
        }

        var serializer = Defaults.JsonSerializer;
        if (serializer is not IUtf8JsonSerializer)
        {
            return serializer.Serialize<object>(instance).GetHashCode();
        }

        using var stream = new JsonHashStream();
        serializer.Serialize<object>(stream, instance);
        return stream.GetHashCodeValue();
    }

    private static TProperty CreateSnapshot<TProperty>(TProperty instance, Type fieldType) where TProperty : class
    {
        if (instance is null)
        {
            return null;
        }

        var serializer = Defaults.JsonSerializer;
        if (serializer is not IUtf8JsonSerializer utf8Serializer)
        {
            return (TProperty)serializer.Deserialize(serializer.Serialize<object>(instance), fieldType);
        }

        // 直接从池化缓冲区读取独立快照，避免先构造 UTF-16 字符串再转回 UTF-8。
        using var stream = new PooledJsonStream();
        serializer.Serialize<object>(stream, instance);
        return (TProperty)utf8Serializer.DeserializeUtf8Bytes(stream.WrittenBytes, fieldType);
    }

    private sealed class JsonHashStream : JsonWriteStream
    {
        private readonly XxHash32 _hash = new();

        public override void Write(ReadOnlySpan<byte> buffer) => _hash.Append(buffer);

        public int GetHashCodeValue() => unchecked((int)_hash.GetCurrentHashAsUInt32());
    }

    private sealed class JsonMismatchException : Exception;

    // 保留首次写入的 UTF-8 数据，供快照反序列化或第二次写入时按块比较。
    private sealed class PooledJsonStream : JsonWriteStream
    {
        private byte[] _buffer;
        private int _length;
        private int _offset = -1;
        private bool _mismatch;

        public ArraySegment<byte> WrittenBytes => new(_buffer, 0, _length);

        public void BeginComparison() => _offset = 0;

        public bool IsMatch => !_mismatch && _offset == _length;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_offset >= 0)
            {
                var remaining = _length - _offset;
                if (_mismatch)
                {
                    throw new JsonMismatchException();
                }

                if (buffer.Length > remaining || !buffer.SequenceEqual(_buffer.AsSpan(_offset, buffer.Length)))
                {
                    // Write 没有取消返回值。预计还剩至少一个默认缓冲区时立即中断，
                    // 否则仅记录差异，避免单块 JSON 因正常差异抛异常。
                    _mismatch = true;
                    if (remaining - buffer.Length >= 16 * 1024)
                    {
                        throw new JsonMismatchException();
                    }

                    return;
                }

                _offset += buffer.Length;
                return;
            }

            var length = checked(_length + buffer.Length);
            if (_buffer == null || length > _buffer.Length)
            {
                var next = ArrayPool<byte>.Shared.Rent(length);
                if (_buffer != null)
                {
                    _buffer.AsSpan(0, _length).CopyTo(next);
                    ReturnBuffer();
                }

                _buffer = next;
            }

            buffer.CopyTo(_buffer.AsSpan(_length));
            _length = length;
        }

        private void ReturnBuffer()
        {
            _buffer.AsSpan(0, _length).Clear();
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _buffer != null)
            {
                ReturnBuffer();
            }

            base.Dispose(disposing);
        }
    }

    private abstract class JsonWriteStream : Stream
    {
        public abstract override void Write(ReadOnlySpan<byte> buffer);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
