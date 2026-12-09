namespace v2rayN.CliProtocol;

/// <summary>
/// Request envelope (spec §1): {"v":1,"token":"...","cmd":"node.select","params":{...}}
/// </summary>
public sealed record CliRequest
{
    public int V { get; init; }
    public string Token { get; init; } = string.Empty;
    public string Cmd { get; init; } = string.Empty;
    public JsonElement? Params { get; init; }
}

/// <summary>
/// Response envelope (spec §1): {"ok":true,"code":0,"msg":"ok","data":{...}}
/// msg is always an English snake_case machine key; localization is the CLI's job.
/// </summary>
public sealed record CliResponse
{
    public bool Ok { get; init; }
    public int Code { get; init; }
    public string Msg { get; init; } = string.Empty;
    public JsonElement? Data { get; init; }

    public static CliResponse Success(JsonElement? data = null)
    {
        return new CliResponse { Ok = true, Code = CliErrors.Ok, Msg = CliMsgs.Ok, Data = data };
    }

    public static CliResponse Fail(int code, string msgKey, JsonElement? data = null)
    {
        return new CliResponse { Ok = false, Code = code, Msg = msgKey, Data = data };
    }
}
