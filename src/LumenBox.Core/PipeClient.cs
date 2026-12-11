using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LumenBox.Core;

/// <summary>Client of the service pipe. Throws ServiceUnavailableException if there is no service or it doesn't answer.</summary>
public static class PipeClient
{
    public static async Task<PipeResponse> SendAsync(PipeRequest request, int timeoutMs = 5000, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try
        {
            using var pipe = new NamedPipeClientStream(".", Protocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Protocol.Json) + "\n");
            await pipe.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false)
                       ?? throw new ServiceUnavailableException(L.T("The service closed the connection without answering."));
            var response = JsonSerializer.Deserialize<PipeResponse>(line, Protocol.Json)
                   ?? throw new ServiceUnavailableException(L.T("The service gave an empty response."));
            Localize(request, response);
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceUnavailableException(L.T("The LumenBox service isn’t responding. Is it installed and running?"));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ServiceUnavailableException(L.T("The LumenBox service doesn’t let this Windows user connect."));
        }
        catch (IOException ex)
        {
            throw new ServiceUnavailableException(L.T("Error talking to the LumenBox service: ") + ex.Message);
        }
        catch (JsonException ex)
        {
            throw new ServiceUnavailableException(L.T("Invalid response from the service: ") + ex.Message);
        }
    }

    /// <summary>The service always answers in English: its texts are shown in the app's language.</summary>
    private static void Localize(PipeRequest request, PipeResponse r)
    {
        if (L.Current == "en") return;
        r.Error = r.Error is null ? null : L.Translate(r.Error);
        // Some commands carry data in Message (JSON, the rescue key): those are left as they are.
        if (r.Message is { Length: > 0 } m && m[0] != '{' && m[0] != '[' && request.Cmd != Commands.RescueKey) r.Message = L.Translate(m);
        if (r.List is not { } list) return;
        if (list.SetupLastResult is { } sr) sr.Message = L.Translate(sr.Message);
        if (list.LibraryLastResult is { } lr0) lr0.Message = L.Translate(lr0.Message);
        if (list.WebPanel is { Error: not null } wp) wp.Error = L.Translate(wp.Error);
        foreach (var i in list.Instances)
        {
            if (i.Error is not null) i.Error = L.Translate(i.Error);
            if (i.StateDetail is not null) i.StateDetail = L.Translate(i.StateDetail);
            if (i.LastResult is { } lr) lr.Message = L.Translate(lr.Message);
        }
    }
}

public sealed class ServiceUnavailableException(string message) : Exception(message);
