using System;
using SmartPCManager.Core;

namespace SmartPCManager.Services;

/// <summary>
/// 界面展示用的状态文案：把枚举值转成中文，避免界面上出现 Running / Disconnected 这类英文状态词。
/// 枚举本身（以及写进日志、协议的英文名）保持不变，只在展示层做映射。
/// </summary>
public static class UiText
{
    /// <summary>模块状态的中文名。</summary>
    public static string ToText(this ModuleState state) => state switch
    {
        ModuleState.NotInitialized => "未初始化",
        ModuleState.Initializing => "初始化中",
        ModuleState.Stopped => "已停止",
        ModuleState.Starting => "启动中",
        ModuleState.Running => "运行中",
        ModuleState.Stopping => "停止中",
        ModuleState.Faulted => "异常",
        _ => state.ToString()
    };

    /// <summary>云端连接状态的中文名。</summary>
    public static string ToText(this CloudConnectionState state) => state switch
    {
        CloudConnectionState.Disconnected => "未连接",
        CloudConnectionState.Connecting => "连接中",
        CloudConnectionState.Connected => "已连接",
        CloudConnectionState.Reconnecting => "重连中",
        CloudConnectionState.Faulted => "连接异常",
        _ => state.ToString()
    };

    /// <summary>
    /// 把协议里传来的状态英文名（如 "Connected"）转成中文；无法识别时原样返回。
    /// </summary>
    public static string CloudStateToText(string? stateName)
    {
        if (string.IsNullOrWhiteSpace(stateName)) return "未知";

        return Enum.TryParse<CloudConnectionState>(stateName, ignoreCase: true, out var state)
            ? state.ToText()
            : stateName;
    }
}
