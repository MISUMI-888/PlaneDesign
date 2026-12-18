using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace PlaneDesign.App;

public partial class App : Application
{
    private int _crashReported;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _crashReported, 1, 0) != 0)
        {
            e.Handled = true;
            return;
        }

        ReportFatalCrash("DispatcherUnhandledException", e.Exception, isTerminating: true);
        e.Handled = true;
        Shutdown(1);
    }

    private void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (Interlocked.CompareExchange(ref _crashReported, 1, 0) != 0)
        {
            return;
        }

        var exceptionText = FormatExceptionObject(e.ExceptionObject);
        var summary = e.ExceptionObject is Exception ex ? ex.Message : "Unknown unhandled exception.";
        ReportFatalCrash("AppDomain.UnhandledException", summary, exceptionText, e.IsTerminating);
    }

    private static void ReportFatalCrash(string source, Exception exception, bool isTerminating)
    {
        ReportFatalCrash(source, exception.Message, exception.ToString(), isTerminating);
    }

    private static void ReportFatalCrash(string source, string summary, string details, bool isTerminating)
    {
        var timestamp = DateTimeOffset.Now;
        var report = BuildCrashReport(timestamp, source, details, isTerminating);
        var (logPath, writeError) = TryWriteCrashLog(timestamp, report);
        var userMessage = BuildUserErrorMessage(summary, logPath, writeError);

        try
        {
            MessageBox.Show(
                userMessage,
                "PlaneDesign - 起動・実行時エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (Exception dialogException)
        {
            Console.Error.WriteLine($"Failed to display crash dialog: {dialogException}");
            Console.Error.WriteLine(userMessage);
        }
    }

    private static string FormatExceptionObject(object? exceptionObject) =>
        exceptionObject switch
        {
            Exception ex => ex.ToString(),
            not null => exceptionObject.ToString() ?? exceptionObject.GetType().FullName ?? "Unknown object",
            null => "UnhandledExceptionEventArgs.ExceptionObject was null."
        };

    private static string BuildCrashReport(
        DateTimeOffset timestamp,
        string source,
        string details,
        bool isTerminating)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Timestamp: {timestamp:O}");
        sb.AppendLine($"Source: {source}");
        sb.AppendLine($"IsTerminating: {isTerminating}");
        sb.AppendLine($"BaseDirectory: {AppContext.BaseDirectory}");
        sb.AppendLine($"OSVersion: {Environment.OSVersion}");
        sb.AppendLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        sb.AppendLine();
        sb.AppendLine(details);
        return sb.ToString();
    }

    private static (string? LogPath, string? WriteError) TryWriteCrashLog(DateTimeOffset timestamp, string report)
    {
        try
        {
            var logDirectory = Path.Combine(Path.GetTempPath(), "PlaneDesign");
            Directory.CreateDirectory(logDirectory);

            var fileName = $"crash-{timestamp:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.log";
            var logPath = Path.Combine(logDirectory, fileName);
            File.WriteAllText(logPath, report, Encoding.UTF8);
            return (logPath, null);
        }
        catch (Exception ex)
        {
            return (null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string BuildUserErrorMessage(string summary, string? logPath, string? writeError)
    {
        var sb = new StringBuilder();
        sb.AppendLine("PlaneDesign で予期しないエラーが発生したため終了します。");
        sb.AppendLine();
        sb.AppendLine($"エラー内容: {summary}");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(logPath))
        {
            sb.AppendLine($"クラッシュログ: {logPath}");
        }
        else if (!string.IsNullOrEmpty(writeError))
        {
            sb.AppendLine($"クラッシュログの出力に失敗しました ({writeError})。");
        }

        return sb.ToString().TrimEnd();
    }
}
