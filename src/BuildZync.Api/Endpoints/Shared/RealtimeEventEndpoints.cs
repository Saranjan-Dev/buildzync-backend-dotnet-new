using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using BuildZync.Api.Endpoints.Tender;

namespace BuildZync.Api.Endpoints.Shared;

public sealed record RealtimeSyncEvent(
    string Topic,
    string? ProjectId,
    string Method,
    string Path,
    DateTimeOffset OccurredAtUtc);

/// <summary>
/// Lightweight in-memory Server-Sent Events (SSE) fan-out hub for instant state-managed
/// UI synchronization across Owner Mobile, Contractor Web, Site Supervisor, and Admin Web.
/// </summary>
public sealed class RealtimeEventBus
{
    private readonly ConcurrentDictionary<Guid, Channel<RealtimeSyncEvent>> _subscribers = new();

    public (Guid Id, ChannelReader<RealtimeSyncEvent> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<RealtimeSyncEvent>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void Publish(string topic, string? projectId, string method, string path)
    {
        if (_subscribers.IsEmpty)
        {
            return;
        }

        var evt = new RealtimeSyncEvent(topic, projectId, method, path, DateTimeOffset.UtcNow);
        foreach (var kv in _subscribers)
        {
            kv.Value.Writer.TryWrite(evt);
        }
    }
}

public static class RealtimeEventEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static IEndpointRouteBuilder MapRealtimeEventEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/realtime/events", StreamEventsAsync)
            .AllowAnonymous()
            .WithTags("Platform Health")
            .WithName("StreamRealtimeSyncEvents")
            .WithSummary("Server-Sent Events (SSE) stream pushing lightweight invalidation signals after mutations.")
            .RequireCors("BuildZyncSessionBrowser");

        return endpoints;
    }

    /// <summary>
    /// Automatically maps any successful write API mutation (POST/PUT/PATCH/DELETE) to a
    /// lightweight realtime topic so every connected portal/mobile client refreshes only the affected slice.
    /// </summary>
    public static IApplicationBuilder UseBuildZyncRealtimeBroadcast(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            await next();

            var method = context.Request.Method;
            if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            {
                return;
            }

            if (context.Response.StatusCode is < 200 or >= 300)
            {
                return;
            }

            var path = context.Request.Path.Value ?? string.Empty;
            if (string.IsNullOrWhiteSpace(path)
                || path.StartsWith("/v1/auth/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/v1/realtime/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/ai/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var bus = context.RequestServices.GetService<RealtimeEventBus>();
            if (bus is null)
            {
                return;
            }

            var projectId = ExtractProjectId(path);
            var topics = ResolveTopics(path);
            foreach (var topic in topics)
            {
                bus.Publish(topic, projectId, method, path);
            }
        });
    }

    private static async Task StreamEventsAsync(
        HttpContext http,
        RealtimeEventBus bus,
        CancellationToken ct)
    {
        // Support EventSource browser clients passing Bearer JWT via query string
        if (!http.Request.Headers.ContainsKey("Authorization")
            && http.Request.Query.TryGetValue("access_token", out var tokenVal)
            && !string.IsNullOrWhiteSpace(tokenVal.ToString()))
        {
            http.Request.Headers.Authorization = $"Bearer {tokenVal.ToString().Trim()}";
        }

        var resolved = await TenderSessionActor.ResolveAsync(http, ct);
        if (!resolved.Authenticated || resolved.Actor is null)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache, no-transform";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        var (subId, reader) = bus.Subscribe();
        try
        {
            await http.Response.WriteAsync(": connected\n\n", ct);
            await http.Response.Body.FlushAsync(ct);

            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(20));
            var waitRead = reader.WaitToReadAsync(ct).AsTask();
            var waitTick = heartbeat.WaitForNextTickAsync(ct).AsTask();

            while (!ct.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(waitRead, waitTick);
                if (completed == waitRead)
                {
                    if (!await waitRead)
                    {
                        break;
                    }

                    while (reader.TryRead(out var evt))
                    {
                        var payload = JsonSerializer.Serialize(evt, JsonOptions);
                        await http.Response.WriteAsync($"event: sync\ndata: {payload}\n\n", ct);
                    }

                    await http.Response.Body.FlushAsync(ct);
                    waitRead = reader.WaitToReadAsync(ct).AsTask();
                }
                else
                {
                    if (!await waitTick)
                    {
                        break;
                    }

                    await http.Response.WriteAsync(": ping\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                    waitTick = heartbeat.WaitForNextTickAsync(ct).AsTask();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client closed SSE stream normally
        }
        finally
        {
            bus.Unsubscribe(subId);
        }
    }

    private static string? ExtractProjectId(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "projects", StringComparison.OrdinalIgnoreCase))
            {
                return segments[i + 1];
            }
        }
        return null;
    }

    private static IReadOnlyList<string> ResolveTopics(string path)
    {
        var lower = path.ToLowerInvariant();
        var topics = new List<string>(3);

        if (lower.Contains("/tender") || lower.Contains("/invitation"))
        {
            topics.Add("tenders");
        }
        if (lower.Contains("/quote") || lower.Contains("/quotation") || lower.Contains("/clarification"))
        {
            topics.Add("quotes");
            topics.Add("tenders");
        }
        if (lower.Contains("/agreement"))
        {
            topics.Add("agreements");
            topics.Add("tenders");
        }
        if (lower.Contains("/company") || lower.Contains("/profile") || lower.Contains("/portfolio")
            || lower.Contains("/contractor/verification") || lower.Contains("/contractors"))
        {
            topics.Add("contractors");
        }
        if (lower.Contains("/verification") || lower.Contains("/admin/"))
        {
            topics.Add("verification");
            topics.Add("contractors");
            topics.Add("notifications");
        }
        if (lower.Contains("/staff"))
        {
            topics.Add("staff");
        }
        if (lower.Contains("/notification") || lower.Contains("/announcement"))
        {
            topics.Add("notifications");
        }
        if (lower.Contains("/projects/") || lower.Contains("/claims") || lower.Contains("/tasks")
            || lower.Contains("/daily-report") || lower.Contains("/attendance") || lower.Contains("/variation")
            || lower.Contains("/handover") || lower.Contains("/chat") || lower.Contains("/procurement")
            || lower.Contains("/payment"))
        {
            topics.Add("workspace");
        }

        if (topics.Count == 0)
        {
            topics.Add("workspace");
        }

        return topics.Distinct(StringComparer.Ordinal).ToArray();
    }
}
