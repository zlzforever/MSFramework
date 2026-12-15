using System;

namespace MicroserviceFramework.Serialization;

/// <summary>
/// 支持 UTF-8 字节数组读写的 JSON 序列化器。对相同的泛型类型和值，
/// 字节数组和流输出应与字符串序列化结果的无 BOM UTF-8 编码一致。
/// </summary>
public interface IUtf8JsonSerializer : IJsonSerializer
{
    /// <summary>
    /// 将对象序列化为 UTF-8 字节数组
    /// </summary>
    /// <typeparam name="T">序列化时使用的声明类型</typeparam>
    /// <param name="obj">待序列化的对象</param>
    /// <returns>UTF-8 字节数组</returns>
    byte[] SerializeToUtf8Bytes<T>(T obj);

    /// <summary>按运行时类型读取 JSON。缓冲区由调用方持有，仅在调用期间有效，不可修改或保留。</summary>
    /// <param name="json">包含 JSON 的有效字节区间。</param>
    /// <param name="type">反序列化目标类型。</param>
    /// <returns>反序列化结果。</returns>
    object DeserializeUtf8Bytes(ArraySegment<byte> json, Type type);
}
