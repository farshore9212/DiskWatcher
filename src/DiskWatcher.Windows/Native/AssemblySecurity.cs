using System.Runtime.InteropServices;

// 强制所有 P/Invoke 仅从 System32 加载系统 DLL，防止以管理员权限从用户可写目录运行时遭受 DLL 搜索顺序劫持。
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
