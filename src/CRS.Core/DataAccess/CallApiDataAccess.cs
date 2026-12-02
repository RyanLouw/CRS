using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CRS.Core.Models;
using CRS.Core.Models.DTO;
using Serilog;

namespace CRS.Core.DataAccess;

public class CallApiDataAccess(HttpClient client)
{
    public virtual async Task<IReadOnlyList<CallInfo>> GetCallsAsync(
      string extension,
      DateOnly date,
      CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            throw new WorkflowException(
                "A telephone extension is required.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "api/3cx/call-logs/by-extension")
        {
            Content = JsonContent.Create(new
            {
                extension,
                callType = "Both",
                date = date.ToDateTime(TimeOnly.MinValue)
            })
        };

        var calls = await SendAsync(request, async (content, token) =>
        {
            var json = await content.ReadAsStringAsync(token);
            return JsonSerializer.Deserialize<List<CallInfo>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }, ct) ?? [];
        var mappedCalls = new List<CallInfo>();

        foreach (var call in calls)
        {
            var callId = call.CallID;

            if (string.IsNullOrWhiteSpace(callId))
            {
                callId = !string.IsNullOrWhiteSpace(call.RecordingID)
                    ? call.RecordingID
                    : call.RecordingKey;
            }

            mappedCalls.Add(call with
            {
                CallID = callId
            });
        }

        return mappedCalls;
    }
    public virtual async Task<byte[]?> GetRecordingAsync(string key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new MissingRecordException("No recording is available.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/3cx/call-logs/call-file/" + Uri.EscapeDataString(key));
        return await SendAsync(request, async (content, token) =>
        {
            var bytes = await content.ReadAsByteArrayAsync(token);
            return bytes.Length == 0 ? null : bytes;
        }, ct, allowNotFound: true);
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request,
        Func<HttpContent, CancellationToken, Task<T?>> readContent, CancellationToken ct, bool allowNotFound = false)
        where T : class
    {
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                Log.Warning("Calls API request failed with status {StatusCode}", (int)response.StatusCode);
                throw new DependencyException("The calls service is unavailable or rejected access. Please try again or contact IT.");
            }
            var result = await readContent(response.Content, ct);
            Log.Information("Calls API request completed");
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Warning("Calls API request timed out");
            throw new DependencyException("The calls service timed out. Please try again.");
        }
        catch (HttpRequestException)
        {
            Log.Warning("Calls API connection failed");
            throw new DependencyException("The calls service could not be reached. Please try again.");
        }
        catch (JsonException)
        {
            Log.Warning("Calls API returned invalid JSON");
            throw new DependencyException("The calls service returned an invalid response. Contact IT.");
        }
    }
}
