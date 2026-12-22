using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace FluxDisplay;

public sealed class AppSettings
{
    public string? GpuSensorId { get; set; }
    public int PollIntervalMs { get; set; } = 1000;
    /// <summary>Tenths of a degree on the case display (the window always shows them).</summary>
    public bool ShowDecimals { get; set; } = true;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FluxDisplay", "settings.json");

    public static AppSettings Load()
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(FilePath))
            {
                // Three flat values: not worth loading a JSON library for
                string json = File.ReadAllText(FilePath);
                Match gpu = Regex.Match(json, "\"GpuSensorId\"\\s*:\\s*\"([^\"]*)\"");
                Match ms = Regex.Match(json, "\"PollIntervalMs\"\\s*:\\s*(\\d{1,6})");
                s.ShowDecimals = !Regex.IsMatch(json, "\"ShowDecimals\"\\s*:\\s*false");
                if (gpu.Success) s.GpuSensorId = gpu.Groups[1].Value;
                if (ms.Success) s.PollIntervalMs = Math.Max(250, Math.Min(10000, int.Parse(ms.Groups[1].Value)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string gpu = GpuSensorId is null ? "null" : $"\"{GpuSensorId}\"";
            File.WriteAllText(FilePath, $"{{\r\n  \"GpuSensorId\": {gpu},\r\n  \"PollIntervalMs\": {PollIntervalMs},\r\n  \"ShowDecimals\": {(ShowDecimals ? "true" : "false")}\r\n}}\r\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// "Start with Windows" as a Task Scheduler logon task, which can start elevated without a UAC prompt.
/// </summary>
public static class StartupTask
{
    private const string TaskName = "FluxDisplay";
    private const int ValidateOnly = 1, CreateOrUpdate = 6, InteractiveToken = 3;

    public static bool IsEnabled()
    {
        object? task = null;
        try
        {
            task = Call(RootFolder(), "GetTask", TaskName);
            return task is not null &&
                   (bool)task.GetType().InvokeMember("Enabled", BindingFlags.GetProperty, null, task, null);
        }
        catch (Exception) { return false; } // not registered
        finally { if (task is not null) Marshal.ReleaseComObject(task); }
    }

    /// <returns>Null on success, otherwise the reason it failed.</returns>
    public static string? Set(bool enabled)
    {
        try
        {
            if (enabled) Register(CreateOrUpdate);
            else if (IsEnabled()) Call(RootFolder(), "DeleteTask", TaskName, 0);
            return null;
        }
        catch (Exception e) { return (e.InnerException ?? e).Message; }
    }

    /// <summary>Has Task Scheduler check the task definition without registering anything.</summary>
    public static string? Validate()
    {
        try { Register(ValidateOnly); return null; }
        catch (Exception e) { return (e.InnerException ?? e).Message; }
    }

    private static void Register(int flags)
    {
        string exe = Assembly.GetExecutingAssembly().Location;
        string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().User!.Value);
        string xml = $"""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Shows CPU and GPU temperature on the Antec Flux Pro case display.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Author"><Exec><Command>"{SecurityElement.Escape(exe)}"</Command><Arguments>--minimized</Arguments><WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe))}</WorkingDirectory></Exec></Actions>
            </Task>
            """;
        object? task = Call(RootFolder(), "RegisterTask", TaskName, xml, flags, null, null, InteractiveToken, null);
        if (task is not null) Marshal.ReleaseComObject(task);
    }

    private static object RootFolder()
    {
        object service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true));
        Call(service, "Connect");
        return Call(service, "GetFolder", "\\")!;
    }

    // Plain late binding: "dynamic" would pull the whole C# runtime binder into memory
    private static object? Call(object target, string method, params object?[] args) =>
        target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args);
}
