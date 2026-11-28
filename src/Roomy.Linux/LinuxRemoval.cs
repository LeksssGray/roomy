using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Roomy.Linux;

internal sealed record RemovalRequest(string Program, IReadOnlyList<string> Arguments, string Explanation);

internal static class LinuxRemoval
{
    static string? Terminal => File.Exists("/usr/bin/xdg-terminal-exec") ? "/usr/bin/xdg-terminal-exec" :
        File.Exists("/usr/bin/x-terminal-emulator") ? "/usr/bin/x-terminal-emulator" : null;

    public static bool IsDebianName(string value) => Regex.IsMatch(value, "^[a-z0-9][a-z0-9.+-]*(?::[a-z0-9-]+)?$");

    public static string? FlatpakReference(string id, string value)
    {
        var parts = value.Split('/');
        if (parts.Length == 3) parts = ["app", ..parts];
        return parts.Length == 4 && parts[0] == "app" && parts[1] == id &&
            parts.All(part => Regex.IsMatch(part, "^[A-Za-z0-9][A-Za-z0-9_.-]*$")) ? string.Join('/', parts) : null;
    }

    internal static string[] AptArguments(string target, bool simulate)
    {
        string[] options = ["--no-auto-remove", "--no-allow-remove-essential", "--no-allow-change-held-packages",
            "-o", "APT::Get::Assume-Yes=false", "remove", "--", target];
        return simulate ? ["-s", ..options] : options;
    }

    public static async Task<RemovalRequest> PrepareAsync(LinuxApplication app, CancellationToken ct)
    {
        var target = app.RemovalTarget ?? throw new InvalidOperationException("Для этой записи штатное удаление недоступно.");
        if (app.Source == LinuxInventory.Steam && uint.TryParse(target, System.Globalization.NumberStyles.None, null, out var id) && id > 0)
        {
            if (!File.Exists("/usr/bin/xdg-open")) throw new InvalidOperationException("Для открытия Steam нужен xdg-open.");
            return new("/usr/bin/xdg-open", [$"steam://uninstall/{id}"], "Steam откроет диалог удаления игры.");
        }
        var terminal = Terminal ?? throw new InvalidOperationException("Для запуска пакетного менеджера установите терминал рабочего стола.");
        string[] prefix = terminal == "/usr/bin/x-terminal-emulator" ? ["-e"] : [];
        if (app.Source == LinuxInventory.Debian && IsDebianName(target))
        {
            if (!File.Exists("/usr/bin/sudo")) throw new InvalidOperationException("Для штатного удаления пакета через терминал нужен sudo.");
            var simulation = await LinuxCommands.ReadAsync("/usr/bin/apt-get", AptArguments(target, simulate: true), ct);
            var affected = simulation is null ? [] : AptRemovals(simulation);
            if (!affected.Any(name => name.Split(':', 2)[0] == target.Split(':', 2)[0]))
                throw new InvalidOperationException("APT не вернул план удаления. Обновите список пакетов.");
            var names = string.Join(", ", affected.Take(20)) + (affected.Length > 20 ? $" и ещё {affected.Length - 20}" : "");
            return new(terminal, [..prefix, "/usr/bin/sudo", "/usr/bin/apt-get", ..AptArguments(target, simulate: false)],
                $"APT показал пакеты к удалению ({affected.Length}): {names}. Проверьте итоговый список в терминале перед подтверждением.");
        }
        if (app.Source == LinuxInventory.Flatpak && FlatpakReference(app.Identifier, target) is { } reference)
        {
            var scope = app.Installation switch
            {
                "user" => "--user",
                "system" or "default" => "--system",
                { } name when Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9_.-]*$") => "--installation=" + name,
                _ => throw new InvalidOperationException("Не удалось определить установку Flatpak."),
            };
            return new(terminal, [..prefix, "/usr/bin/flatpak", "uninstall", scope, reference],
                "Flatpak покажет итоговый список в терминале. Команда сохраняет пользовательские данные приложения.");
        }
        throw new InvalidOperationException("Не удалось определить безопасную команду для этой программы.");
    }

    internal static string[] AptRemovals(string plan) => plan.Split('\n')
        .Where(line => line.StartsWith("Remv ", StringComparison.Ordinal))
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Where(fields => fields.Length > 1 && IsDebianName(fields[1]))
        .Select(fields => fields[1]).Distinct(StringComparer.Ordinal).ToArray();

    public static void Open(RemovalRequest request)
    {
        var info = new ProcessStartInfo(request.Program);
        foreach (var argument in request.Arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
    }
}
