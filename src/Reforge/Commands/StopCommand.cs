using System.CommandLine;
using System.Net;
using System.Net.Sockets;

namespace Reforge.Commands;

public static class StopCommand
{
    public static Command Create(Option<string?> solutionOption)
    {
        var command = new Command("stop", "Stop a running reforge hot server and clean up its port file");

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var solutionPath = parseResult.GetValue(solutionOption);
            var args = solutionPath is null ? Array.Empty<string>() : new[] { "--solution", solutionPath };

            var advertisement = ServerClient.FindPortAdvertisement(args);
            if (advertisement is null)
            {
                Console.WriteLine("No running server found.");
                return;
            }

            // Parsed through ServerClient so `stop` understands both the v1 port file and the bare
            // "just a port number" one a pre-v1 server leaves behind. Stopping a server must work
            // across versions even when relaying to it would not — otherwise the fix for a
            // version mismatch ("run reforge stop") would itself need a matching build.
            var endpoint = advertisement.Endpoint;
            if (endpoint is null)
            {
                ReportStaleAdvertisement(advertisement, "invalid contents");
                return;
            }

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, cancellationToken);

                var stream = client.GetStream();
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                using var reader = new StreamReader(stream);

                var request = endpoint.Instance is { } instance
                    ? ServerClient.ScopedShutdownRequest(instance)
                    : ServerClient.ShutdownRequest;
                await writer.WriteLineAsync(request);
                client.Client.Shutdown(SocketShutdown.Send);
                var response = await reader.ReadToEndAsync(cancellationToken);
                if (endpoint.Instance is not null &&
                    !response.TrimEnd().EndsWith(ServerClient.ShutdownAcknowledgement, StringComparison.Ordinal))
                {
                    ReportStaleAdvertisement(advertisement, "server instance no longer matches");
                    return;
                }

                Console.WriteLine("Server stopped.");
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                ReportStaleAdvertisement(advertisement, "server not responding");
            }
        });

        return command;
    }

    private static void ReportStaleAdvertisement(ServerClient.PortAdvertisement advertisement, string reason)
    {
        Console.WriteLine(ServerClient.TryRemoveStaleAdvertisement(advertisement)
            ? $"Removed stale port file ({reason})."
            : $"Could not stop the server ({reason}).");
    }
}
