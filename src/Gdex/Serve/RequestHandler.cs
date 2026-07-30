using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gdex.Serve;

/// <summary>
/// Turns one JSON-lines request into one JSON-lines response.
/// </summary>
/// <remarks>
/// Requests look like <c>{"id":1,"cmd":"list","profile":"sts2","args":{"path":"images"}}</c> and
/// responses like <c>{"id":1,"ok":true,"result":…}</c>. Every failure becomes an <c>ok:false</c>
/// response rather than an exception, so one bad request never ends the session.
/// </remarks>
public sealed class RequestHandler(Func<string, string?, JsonNode?, JsonNode?> execute)
{
    public string Handle(string line)
    {
        JsonNode? id = null;
        try
        {
            var request = JsonNode.Parse(line)
                          ?? throw new GdexException("empty request");

            id = request["id"]?.DeepClone();
            string command = request["cmd"]?.GetValue<string>()
                             ?? throw new GdexException("request has no 'cmd'");

            var result = execute(command, request["profile"]?.GetValue<string>(), request["args"]);
            return Respond(id, new JsonObject { ["ok"] = true, ["result"] = result });
        }
        catch (JsonException e)
        {
            return Respond(id, new JsonObject { ["ok"] = false, ["error"] = $"invalid JSON: {e.Message}" });
        }
        catch (GdexException e)
        {
            return Respond(id, new JsonObject { ["ok"] = false, ["error"] = e.Message });
        }
        catch (Exception e)
        {
            return Respond(id, new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"{e.GetType().Name}: {e.Message}",
            });
        }
    }

    private static string Respond(JsonNode? id, JsonObject body)
    {
        if (id is not null) body["id"] = id;
        return body.ToJsonString();
    }
}
