namespace MicroserviceFramework.Common;

/// <summary>统一响应的成功状态，供基础设施判断业务结果。</summary>
public interface IApiResult
{
    /// <summary>业务是否成功。</summary>
    bool Success { get; }

    /// <summary>
    /// 业务结果码。
    /// </summary>
    int Code { get; }

    /// <summary>
    /// 业务结果消息。
    /// </summary>
    string Msg { get; }
}
