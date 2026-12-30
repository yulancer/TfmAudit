using System.Text;
using NuGetTrace;

Console.OutputEncoding = Encoding.UTF8;
try
{
    return CommandLine.Run(args);
}
catch (Exception error)
{
    Console.Error.WriteLine($"Ошибка nuget-trace: {error.Message}");
    return 1;
}
