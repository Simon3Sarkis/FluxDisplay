using System.Runtime.InteropServices;
using System.Text.Json;

namespace FluxDisplay;

public sealed class AppSettings
{
    private const string TaskName = "FluxDisplay";

    // Task Scheduler 2.0 COM constants
    private const int TASK_CREATE_OR_UPDATE = 6;
    private const int TASK_LOGON_INTERACTIVE_TOKEN = 3;
    private const int TASK_RUNLEVEL_HIGHEST = 1;
    private const int TASK_TRIGGER_LOGON = 9;
    private const int TASK_ACTION_EXEC = 0;
    private const int TASK_INSTANCES_IGNORE_NEW = 2;

    public string? CpuSensorId { get; set; }
    public string? GpuSensorId { get; set; }
    public int PollIntervalMs { get; set; } = 1000;
    public bool StartMinimized { get; set; } = true;

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FluxDisplay",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    loaded.PollIntervalMs = Math.Clamp(loaded.PollIntervalMs, 250, 10000);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupted
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Non-fatal
        }
    }

    /// <summary>
    /// Checks Windows Task Scheduler directly via the native in-process COM API (Schedule.Service),
    /// avoiding spawning schtasks.exe.
    /// </summary>
    public static bool IsStartWithWindowsEnabled()
    {
        dynamic? service = null;
        dynamic? folder = null;
        dynamic? task = null;
        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
                return false;

            service = Activator.CreateInstance(serviceType);
            if (service is null)
                return false;

            service.Connect();
            folder = service.GetFolder("\\");
            task = folder.GetTask(TaskName);
            return task is not null && (bool)task.Enabled;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseCom(task);
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    /// <summary>
    /// Registers or removes an ONLOGON task using the native Windows Task Scheduler 2.0 COM API
    /// (taskschd.dll) with no external process spawning.
    /// </summary>
    public static bool SetStartWithWindows(bool enabled, out string? errorMessage)
    {
        errorMessage = null;
        dynamic? service = null;
        dynamic? folder = null;
        dynamic? taskDef = null;
        dynamic? trigger = null;
        dynamic? action = null;

        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
            {
                errorMessage = "Windows Task Scheduler COM service is unavailable.";
                return false;
            }

            service = Activator.CreateInstance(serviceType);
            if (service is null)
            {
                errorMessage = "Could not initialize Windows Task Scheduler service.";
                return false;
            }

            service.Connect();
            folder = service.GetFolder("\\");

            if (!enabled)
            {
                try
                {
                    folder.DeleteTask(TaskName, 0);
                }
                catch (FileNotFoundException)
                {
                    // Already removed
                }
                catch (COMException ex) when ((uint)ex.HResult == 0x80070002)
                {
                    // ERROR_FILE_NOT_FOUND — already removed
                }
                return true;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                errorMessage = "Could not determine application executable path.";
                return false;
            }

            taskDef = service.NewTask(0);
            taskDef.RegistrationInfo.Description = "FluxDisplay lightweight CPU/GPU monitor for the Antec Flux Pro case display.";
            taskDef.RegistrationInfo.Author = Environment.UserName;

            taskDef.Principal.LogonType = TASK_LOGON_INTERACTIVE_TOKEN;
            taskDef.Principal.RunLevel = TASK_RUNLEVEL_HIGHEST;

            taskDef.Settings.Enabled = true;
            taskDef.Settings.DisallowStartIfOnBatteries = false;
            taskDef.Settings.StopIfGoingOnBatteries = false;
            taskDef.Settings.ExecutionTimeLimit = "PT0S"; // Never auto-stop after 72h
            taskDef.Settings.AllowHardTerminate = true;
            taskDef.Settings.StartWhenAvailable = true;
            taskDef.Settings.MultipleInstances = TASK_INSTANCES_IGNORE_NEW;

            trigger = taskDef.Triggers.Create(TASK_TRIGGER_LOGON);
            trigger.UserId = string.IsNullOrEmpty(Environment.UserDomainName)
                ? Environment.UserName
                : $"{Environment.UserDomainName}\\{Environment.UserName}";
            trigger.Enabled = true;

            action = taskDef.Actions.Create(TASK_ACTION_EXEC);
            action.Path = exePath;
            action.Arguments = "--minimized";
            action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty;

            folder.RegisterTaskDefinition(
                TaskName,
                taskDef,
                TASK_CREATE_OR_UPDATE,
                null,
                null,
                TASK_LOGON_INTERACTIVE_TOKEN,
                null);

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
        finally
        {
            ReleaseCom(action);
            ReleaseCom(trigger);
            ReleaseCom(taskDef);
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.ReleaseComObject(obj);
            }
            catch
            {
                // Ignore cleanup failure
            }
        }
    }
}
