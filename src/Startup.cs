using System.Diagnostics;
using Microsoft.Win32;

namespace QLaunch;

/// <summary>
/// 开机自启。优先注册当前用户的"登录时"计划任务：Run 键由资源管理器在系统空闲后才处理，
/// 登录后常被推迟几分钟才启动；计划任务挂在登录事件上，登录完成即拉起。
/// 计划任务不可用（组策略禁用、任务计划服务未运行）时退回 Run 键。
/// </summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QLaunch";
    private const string TaskName = "QLaunch";
    private const string TaskDescription = "QLaunch 启动器：登录后常驻托盘，Alt+Space 唤出";
    private const string TaskArguments = "--minimized";

    // Task Scheduler COM 常量，命名与 Windows SDK 保持一致
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExec = 0;
    private const int TaskInstancesIgnoreNew = 3;
    private const int TaskRunLevelLimited = 0;

    /// <summary>
    /// 写入或清除开机自启。启用时优先创建计划任务并删掉旧的 Run 键；创建失败退回 Run 键。
    /// 关闭时两条路径一起清理。
    /// </summary>
    /// <param name="enable">true 注册自启，false 移除。</param>
    /// <returns>无返回值。</returns>
    public static void Register(bool enable)
    {
        string? exe = Environment.ProcessPath;
        if (!enable || string.IsNullOrEmpty(exe))
        {
            RemoveTask();
            RemoveRunValue();
            return;
        }
        if (TaskMatches(exe))
        {
            RemoveRunValue();
            return;
        }
        if (TryRegisterTask(exe))
        {
            RemoveRunValue();
            return;
        }
        SetRunValue(exe);
    }

    /// <summary>
    /// 已注册的任务是否正好指向当前 exe：便携版换目录后要跟着改，否则每次启动都重注册一遍。
    /// </summary>
    private static bool TaskMatches(string exe)
    {
        try
        {
            dynamic root = ConnectRoot();
            dynamic task = root.GetTask(TaskName);
            dynamic definition = task.Definition;
            dynamic action = definition.Actions.Item(1);
            return task.Enabled
                && definition.Actions.Count == 1
                && string.Equals((string)action.Path, exe, StringComparison.OrdinalIgnoreCase)
                && string.Equals((string)action.Arguments, TaskArguments, StringComparison.Ordinal);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"[startup] 读取计划任务失败: {e.Message}");
            return false;
        }
    }

    private static bool TryRegisterTask(string exe)
    {
        try
        {
            dynamic service = ConnectService();
            dynamic root = service.GetFolder("\\");
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = TaskDescription;
            definition.Settings.Enabled = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            // 托盘程序常驻，不能被默认的 72 小时执行上限杀掉
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = TaskInstancesIgnoreNew;

            dynamic trigger = definition.Triggers.Create(TaskTriggerLogon);
            trigger.UserId = CurrentUser();

            dynamic action = definition.Actions.Create(TaskActionExec);
            action.Path = exe;
            action.Arguments = TaskArguments;
            action.WorkingDirectory = Path.GetDirectoryName(exe) ?? "";

            dynamic principal = definition.Principal;
            principal.UserId = CurrentUser();
            principal.LogonType = TaskLogonInteractiveToken;
            principal.RunLevel = TaskRunLevelLimited;

            root.RegisterTaskDefinition(TaskName, definition, TaskCreateOrUpdate, null, null,
                TaskLogonInteractiveToken);
            return true;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"[startup] 计划任务注册失败，改用 Run 键: {e.Message}");
            return false;
        }
    }

    private static void RemoveTask()
    {
        try
        {
            ConnectRoot().DeleteTask(TaskName, 0);
        }
        catch (Exception e)
        {
            // 从未启用过时任务不存在，属正常情况；运行中的任务删不掉时至少先停用，
            // 下次登录不再拉起，等下次手动启动时再走一遍删除。
            Debug.WriteLine($"[startup] 删除计划任务失败: {e.Message}");
            try
            {
                ConnectRoot().GetTask(TaskName).Enabled = false;
            }
            catch (Exception disableError)
            {
                Debug.WriteLine($"[startup] 停用计划任务失败: {disableError.Message}");
            }
        }
    }

    private static dynamic ConnectService()
    {
        Type? type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("任务计划服务不可用");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    private static dynamic ConnectRoot() => ConnectService().GetFolder("\\");

    private static string CurrentUser() => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static void SetRunValue(string exe)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKey);
        key?.SetValue(ValueName, $"\"{exe}\" {TaskArguments}");
    }

    private static void RemoveRunValue() =>
        Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?.DeleteValue(ValueName, throwOnMissingValue: false);
}
