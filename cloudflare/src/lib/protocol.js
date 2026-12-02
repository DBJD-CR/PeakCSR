// 握手协议版本, 只有 wire 格式变化时才递增, 与模组版本号无关
//
// 改这里必须同步改 C# 端 (PcsrProtocol.CurrentProtocolVersion)
export const PROTOCOL_VERSION = 2;
