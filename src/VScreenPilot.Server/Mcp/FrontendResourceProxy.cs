using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using VScreenPilot.Ipc;
using VScreenPilot.Platform.Logging;
using VScreenPilot.Server.Infrastructure;

namespace VScreenPilot.Mcp;

/// <summary>vsp://artifacts 资源代理：实际文件在 daemon 的 artifact 目录里。</summary>
internal sealed class FrontendResourceProxy
{
    private const string ArtifactPrefix = "vsp://artifacts/";
    private readonly DaemonSupervisor _supervisor;
    private readonly LogRing _log;

    public FrontendResourceProxy(DaemonSupervisor supervisor, LogRing log)
    {
        _supervisor = supervisor;
        _log = log;
    }

    public async ValueTask<ListResourcesResult> ListAsync(
        RequestContext<ListResourcesRequestParams> context, CancellationToken cancellationToken)
    {
        try
        {
            JsonObject result = await _supervisor.RequestAsync(
                "resource_list",
                new JsonObject { ["cursor"] = context.Params?.Cursor },
                10_000,
                cancellationToken).ConfigureAwait(false);

            JsonObject? payload = result["result"] as JsonObject;
            var resources = new List<Resource>();

            if (payload?["resources"] is JsonArray items)
            {
                foreach (JsonNode? item in items)
                {
                    if (item is not JsonObject json)
                    {
                        continue;
                    }

                    resources.Add(new Resource
                    {
                        Uri = json["uri"]?.GetValue<string>() ?? string.Empty,
                        Name = json["name"]?.GetValue<string>() ?? "artifact.png",
                        MimeType = json["mimeType"]?.GetValue<string>() ?? "image/png",
                        Size = json["size"]?.GetValue<long>(),
                    });
                }
            }

            return new ListResourcesResult
            {
                Resources = resources,
                NextCursor = payload?["next_cursor"]?.GetValue<string>(),
            };
        }
        catch (ToolRpcException exception)
        {
            _log.Warn($"资源列表不可用: {exception.Message}");
            return new ListResourcesResult { Resources = new List<Resource>() };
        }
    }

    public async ValueTask<ReadResourceResult> ReadAsync(
        RequestContext<ReadResourceRequestParams> context, CancellationToken cancellationToken)
    {
        string uri = context.Params?.Uri ?? string.Empty;

        if (!uri.StartsWith(ArtifactPrefix, StringComparison.Ordinal))
        {
            throw new McpException($"Unknown resource: {uri}");
        }

        try
        {
            JsonObject result = await _supervisor.RequestAsync(
                "resource_read",
                new JsonObject { ["uri"] = uri },
                30_000,
                cancellationToken).ConfigureAwait(false);
            JsonObject? payload = result["result"] as JsonObject;
            string base64 = payload?["content_base64"]?.GetValue<string>()
                ?? throw new McpException($"Resource not found: {uri}");

            return new ReadResourceResult
            {
                Contents =
                [
                    new BlobResourceContents
                    {
                        Uri = uri,
                        MimeType = payload["mimeType"]?.GetValue<string>() ?? "image/png",
                        Blob = Convert.FromBase64String(base64),
                    },
                ],
            };
        }
        catch (ToolRpcException exception)
        {
            throw new McpException($"Resource unavailable: {uri}: {exception.Message}");
        }
    }
}
