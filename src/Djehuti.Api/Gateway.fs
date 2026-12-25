module Djehuti.Api.Gateway

// Djehuti Suite MCP Gateway (Executive Order 2026-12-25).
//
//   assistant --(MCP/HTTPS + OAuth 2.1)--> /mcp --(account-isolated routing)--> agent hub
//   Djehuti Connection Service --(outbound WSS, agent token)--> /gateway/agent
//
// Three separate credentials: agent token (service <-> gateway), assistant
// OAuth token (assistant <-> gateway) and a per-call signed invocation
// envelope (gateway -> service). Docs: DjehutiSuite docs/architecture/MCP_GATEWAY.md

open System
open System.Collections.Concurrent
open System.Net.WebSockets
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Npgsql

// ── Helpers ──────────────────────────────────────────────────────────────

let publicBase () =
    match Environment.GetEnvironmentVariable "GATEWAY_PUBLIC_URL" with
    | null | "" -> "https://lagdaemon.com"
    | s -> s.TrimEnd('/')

let validClasses = [ "read"; "edit"; "render"; "export"; "control" ]
let private maxJobsPerUser = 16
let private maxCallsPerMinute = 240
let private maxArgBytes = 512 * 1024

let sha256Hex (s: string) = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes s)).ToLowerInvariant()
let private b64url (b: byte[]) = Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=')
let private randomToken (prefix: string) = prefix + b64url (RandomNumberGenerator.GetBytes 32)
let private hmacHex (key: byte[]) (s: string) = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes s)).ToLowerInvariant()
let private serverSecret () = Convert.FromBase64String(Environment.GetEnvironmentVariable "JWT_SIGNING_KEY")
let private enc (s: string) = Net.WebUtility.HtmlEncode s
let private jsonOpts = JsonSerializerOptions(JsonSerializerDefaults.Web)

let private exec (sql: string) (ps: (string * obj) list) =
    use conn = Database.openConnection ()
    use cmd = new NpgsqlCommand(sql, conn)
    for (k, v) in ps do
        cmd.Parameters.AddWithValue(k, (if isNull v then box DBNull.Value else v)) |> ignore
    cmd.ExecuteNonQuery() |> ignore

let private query (sql: string) (ps: (string * obj) list) (read: NpgsqlDataReader -> 'a) : 'a list =
    use conn = Database.openConnection ()
    use cmd = new NpgsqlCommand(sql, conn)
    for (k, v) in ps do
        cmd.Parameters.AddWithValue(k, (if isNull v then box DBNull.Value else v)) |> ignore
    use r = cmd.ExecuteReader() :?> NpgsqlDataReader
    [ while r.Read() do yield read r ]

let ensureSchema () =
    exec """
    CREATE TABLE IF NOT EXISTS gw_agents (
        id UUID PRIMARY KEY, user_id UUID NOT NULL, machine_name TEXT NOT NULL,
        token_hash TEXT NOT NULL UNIQUE, created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
        last_seen TIMESTAMPTZ, revoked_at TIMESTAMPTZ);
    CREATE INDEX IF NOT EXISTS gw_agents_user ON gw_agents(user_id);
    CREATE TABLE IF NOT EXISTS gw_clients (
        client_id TEXT PRIMARY KEY, client_name TEXT NOT NULL, redirect_uris TEXT NOT NULL,
        created_at TIMESTAMPTZ NOT NULL DEFAULT now());
    CREATE TABLE IF NOT EXISTS gw_grants (
        id UUID PRIMARY KEY, user_id UUID NOT NULL, client_id TEXT NOT NULL, client_name TEXT NOT NULL,
        scopes TEXT NOT NULL, apps TEXT NOT NULL, created_at TIMESTAMPTZ NOT NULL DEFAULT now(), revoked_at TIMESTAMPTZ);
    CREATE INDEX IF NOT EXISTS gw_grants_user ON gw_grants(user_id);
    CREATE TABLE IF NOT EXISTS gw_codes (
        code_hash TEXT PRIMARY KEY, grant_id UUID NOT NULL, client_id TEXT NOT NULL, redirect_uri TEXT NOT NULL,
        code_challenge TEXT NOT NULL, expires_at TIMESTAMPTZ NOT NULL, used BOOLEAN NOT NULL DEFAULT FALSE);
    CREATE TABLE IF NOT EXISTS gw_tokens (
        token_hash TEXT PRIMARY KEY, kind TEXT NOT NULL, grant_id UUID NOT NULL,
        expires_at TIMESTAMPTZ NOT NULL, revoked_at TIMESTAMPTZ);
    CREATE INDEX IF NOT EXISTS gw_tokens_grant ON gw_tokens(grant_id);
    CREATE TABLE IF NOT EXISTS gw_audit (
        id BIGSERIAL PRIMARY KEY, at TIMESTAMPTZ NOT NULL DEFAULT now(), user_id UUID, grant_id UUID, agent_id UUID,
        app_id TEXT, tool TEXT, class TEXT, status TEXT, duration_ms INT, detail TEXT);
    CREATE INDEX IF NOT EXISTS gw_audit_user ON gw_audit(user_id, at DESC);
    """ []

let private audit (userId: Guid) (grantId: Guid) (agentId: Guid) appId tool cls status (ms: int) (detail: string) =
    try
        exec "INSERT INTO gw_audit (user_id, grant_id, agent_id, app_id, tool, class, status, duration_ms, detail) VALUES (@u,@g,@a,@app,@t,@c,@s,@ms,@d)"
            [ "u", box userId; "g", box grantId; "a", box agentId; "app", box appId; "t", box tool; "c", box cls
              "s", box status; "ms", box ms; "d", box (if isNull detail then null elif detail.Length > 500 then detail.Substring(0, 500) else detail) ]
    with ex -> printfn "[Gateway] audit failed: %s" ex.Message

// ── Authentication of account (cookie / bearer JWT) ──────────────────────

let private accountUser (ctx: HttpContext) : (Guid * string) option =
    let claims =
        match ctx.Request.Cookies.TryGetValue("djehuti_auth") with
        | true, t -> Auth.verifyToken t
        | _ ->
            match ctx.Request.Headers.TryGetValue("Authorization") with
            | true, v when v.Count > 0 && v.[0].StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ->
                Auth.verifyToken (v.[0].Substring(7).Trim())
            | _ -> None
    match claims with
    | Some c ->
        match Guid.TryParse c.UserId with
        | true, g -> Some(g, c.Email)
        | _ -> None
    | None -> None

// ── Agent hub ────────────────────────────────────────────────────────────

type AgentConn(agentId: Guid, userId: Guid, machine: string, ws: WebSocket) =
    member val AgentId = agentId
    member val UserId = userId
    member val Machine = machine
    member val Socket = ws
    member val Key: byte[] = RandomNumberGenerator.GetBytes 32
    member val Apps: JsonArray = JsonArray() with get, set
    member val ConnectedAt = DateTimeOffset.UtcNow
    member val SendLock = new SemaphoreSlim(1, 1)
    member this.SendAsync(text: string) : Task =
        task {
            do! this.SendLock.WaitAsync()
            try
                if ws.State = WebSocketState.Open then
                    do! ws.SendAsync(ArraySegment<byte>(Encoding.UTF8.GetBytes text), WebSocketMessageType.Text, true, CancellationToken.None)
            finally
                this.SendLock.Release() |> ignore
        }

type Job(id: string, userId: Guid, grantId: Guid, agentId: Guid, appId: string, tool: string, cls: string) =
    member val Id = id
    member val UserId = userId
    member val GrantId = grantId
    member val AgentId = agentId
    member val AppId = appId
    member val Tool = tool
    member val Class = cls
    member val Created = DateTimeOffset.UtcNow
    member val Status = "running" with get, set
    member val Result: JsonNode = null with get, set
    member val Error: string = null with get, set
    member val Done = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

let private agents = ConcurrentDictionary<Guid, AgentConn>()
let private jobs = ConcurrentDictionary<string, Job>()
let private rate = ConcurrentDictionary<Guid, ConcurrentQueue<DateTimeOffset>>()

let private rateOk (userId: Guid) =
    let q = rate.GetOrAdd(userId, fun _ -> ConcurrentQueue<DateTimeOffset>())
    let now = DateTimeOffset.UtcNow
    let mutable head = Unchecked.defaultof<DateTimeOffset>
    while q.TryPeek(&head) && now - head > TimeSpan.FromMinutes 1.0 do
        q.TryDequeue(&head) |> ignore
    if q.Count >= maxCallsPerMinute then false
    else
        q.Enqueue now
        true

let private sweepJobs () =
    let cutoff = DateTimeOffset.UtcNow.AddHours(-1.0)
    for kv in jobs do
        if kv.Value.Created < cutoff then jobs.TryRemove kv.Key |> ignore

let private tryAbort (ws: WebSocket) = try ws.Abort() with _ -> ()

let private disconnectAgent (agentId: Guid) =
    match agents.TryGetValue agentId with
    | true, a ->
        try a.Socket.Abort() with _ -> ()
    | _ -> ()

let private userAgents (userId: Guid) = agents.Values |> Seq.filter (fun a -> a.UserId = userId) |> List.ofSeq

let private strOf (n: JsonNode) (k: string) =
    match n with
    | :? JsonObject as o ->
        match o.TryGetPropertyValue k with
        | true, v when not (isNull v) -> (try v.GetValue<string>() with _ -> v.ToJsonString())
        | _ -> null
    | _ -> null

// all app instances of an account: (agent, app node)
let private userApps (userId: Guid) =
    [ for a in userAgents userId do
        for n in a.Apps do
            if not (isNull n) then yield (a, n) ]

type Grant = { Id: Guid; UserId: Guid; ClientName: string; Scopes: string list; Apps: string list }

let private grantAllowsApp (g: Grant) (appId: string) = List.contains "*" g.Apps || List.contains appId g.Apps

let private lookupAccessToken (raw: string) : Grant option =
    query """SELECT g.id, g.user_id, g.client_name, g.scopes, g.apps FROM gw_tokens t JOIN gw_grants g ON g.id = t.grant_id
             WHERE t.token_hash=@h AND t.kind='access' AND t.revoked_at IS NULL AND t.expires_at > now() AND g.revoked_at IS NULL"""
        [ "h", box (sha256Hex raw) ]
        (fun r -> { Id = r.GetGuid 0; UserId = r.GetGuid 1; ClientName = r.GetString 2
                    Scopes = r.GetString 3 |> fun s -> s.Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
                    Apps = r.GetString 4 |> fun s -> s.Split(',', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray })
    |> List.tryHead

// ── Tool invocation (assistant -> app) ───────────────────────────────────

let private findTool (appNode: JsonNode) (tool: string) : JsonNode option =
    match appNode with
    | :? JsonObject as o ->
        match o.TryGetPropertyValue "tools" with
        | true, (:? JsonArray as ts) ->
            ts |> Seq.tryFind (fun t -> strOf t "name" = tool)
        | _ -> None
    | _ -> None

let private toolClass (t: JsonNode) =
    match strOf t "class" with
    | null -> "control"
    | c when List.contains c validClasses -> c
    | _ -> "control"

let private resolveApp (g: Grant) (appId: string) (instance: string) : Result<AgentConn * JsonNode, string> =
    if not (grantAllowsApp g appId) then Error $"This assistant is not authorized for application '{appId}'."
    else
        let matches =
            userApps g.UserId
            |> List.filter (fun (_, n) -> strOf n "appId" = appId && (isNull instance || strOf n "instanceId" = instance))
        match matches with
        | [] -> Error $"No running instance of '{appId}' is connected for this account."
        | [ m ] -> Ok m
        | many ->
            let ids = String.Join(", ", many |> List.map (fun (_, n) -> strOf n "instanceId"))
            Error ("Several instances of '" + appId + "' are connected; pass 'instance' (one of: " + ids + ").")

let private jobJson (j: Job) =
    let o = JsonObject()
    o["jobId"] <- JsonValue.Create j.Id
    o["status"] <- JsonValue.Create j.Status
    o["app"] <- JsonValue.Create j.AppId
    o["tool"] <- JsonValue.Create j.Tool
    if not (isNull j.Result) then o["result"] <- j.Result.DeepClone()
    if not (isNull j.Error) then o["error"] <- JsonValue.Create j.Error
    o

let private waitJob (j: Job) (seconds: int) : Task =
    task {
        if j.Status = "running" && seconds > 0 then
            let! _ = Task.WhenAny(j.Done.Task, Task.Delay(TimeSpan.FromSeconds(float (min seconds 55))))
            ()
    }

let private invoke (g: Grant) (appId: string) (instance: string) (tool: string) (args: JsonNode) (waitSec: int) : Task<Result<Job, string>> =
    task {
        sweepJobs ()
        match resolveApp g appId instance with
        | Error e -> return Error e
        | Ok(agent, appNode) ->
            match findTool appNode tool with
            | None -> return Error $"Application '{appId}' does not publish a tool named '{tool}'."
            | Some t ->
                let cls = toolClass t
                let argsJson = if isNull args then "{}" else args.ToJsonString()
                if not (List.contains cls g.Scopes) then
                    audit g.UserId g.Id agent.AgentId appId tool cls "denied" 0 "scope"
                    return Error $"Tool '{tool}' needs the '{cls}' permission, which this assistant was not granted."
                elif argsJson.Length > maxArgBytes then return Error "Arguments too large."
                elif not (rateOk g.UserId) then return Error "Rate limit exceeded; retry shortly."
                elif (jobs.Values |> Seq.filter (fun j -> j.UserId = g.UserId && j.Status = "running") |> Seq.length) >= maxJobsPerUser then
                    return Error "Too many operations are already running for this account."
                else
                    let jobId = Guid.NewGuid().ToString("N")
                    let job = Job(jobId, g.UserId, g.Id, agent.AgentId, appId, tool, cls)
                    jobs[jobId] <- job
                    let instanceId = strOf appNode "instanceId"
                    let nonce = b64url (RandomNumberGenerator.GetBytes 16)
                    let exp = DateTimeOffset.UtcNow.AddMinutes(2.0).ToUnixTimeSeconds()
                    // The assistant's identity (grant + display name) is signed too, so the local service can route its
                    // conversation to the right per-assistant panel and nobody can speak as another assistant.
                    let assistantName = Convert.ToBase64String(Encoding.UTF8.GetBytes(g.ClientName))
                    let canon = $"{jobId}|{instanceId}|{tool}|{cls}|{nonce}|{exp}|{g.UserId}|{g.Id}|{assistantName}|{sha256Hex argsJson}"
                    let msg = JsonObject()
                    msg["type"] <- JsonValue.Create "call"
                    msg["id"] <- JsonValue.Create jobId
                    msg["instanceId"] <- JsonValue.Create instanceId
                    msg["tool"] <- JsonValue.Create tool
                    msg["class"] <- JsonValue.Create cls
                    msg["arguments"] <- (if isNull args then JsonObject() :> JsonNode else args.DeepClone())
                    msg["nonce"] <- JsonValue.Create nonce
                    msg["exp"] <- JsonValue.Create exp
                    msg["userId"] <- JsonValue.Create(g.UserId.ToString())
                    msg["grantId"] <- JsonValue.Create(g.Id.ToString())
                    msg["assistantName"] <- JsonValue.Create assistantName
                    msg["sig"] <- JsonValue.Create(hmacHex agent.Key canon)
                    do! agent.SendAsync(msg.ToJsonString())
                    do! waitJob job waitSec
                    return Ok job
    }

let private finishJob (agent: AgentConn) (msg: JsonNode) =
    let id = strOf msg "id"
    match (if isNull id then (false, Unchecked.defaultof<Job>) else jobs.TryGetValue id) with
    | true, j when j.AgentId = agent.AgentId ->   // account/agent isolation: only the owning agent may finish a job
        let ok = (match msg["ok"] with | null -> false | v -> (try v.GetValue<bool>() with _ -> false))
        if ok then
            j.Status <- "completed"
            j.Result <- (match msg["result"] with | null -> null | r -> r.DeepClone())
        else
            j.Status <- "failed"
            j.Error <- (match strOf msg "error" with | null -> "Application reported a failure." | e -> e)
            j.Result <- (match msg["result"] with | null -> null | r -> r.DeepClone())
        audit j.UserId j.GrantId j.AgentId j.AppId j.Tool j.Class j.Status (int (DateTimeOffset.UtcNow - j.Created).TotalMilliseconds) j.Error
        j.Done.TrySetResult true |> ignore
    | _ -> ()

let private receiveText (ws: WebSocket) (ct: CancellationToken) : Task<string option> =
    task {
        let buf = Array.zeroCreate<byte> 16384
        use ms = new IO.MemoryStream()
        let mutable fin = false
        let mutable closed = false
        while not fin && not closed do
            let! r = ws.ReceiveAsync(ArraySegment<byte>(buf), ct)
            if r.MessageType = WebSocketMessageType.Close then closed <- true
            else
                ms.Write(buf, 0, r.Count)
                if ms.Length > 8L * 1024L * 1024L then closed <- true
                fin <- r.EndOfMessage
        return (if closed then None else Some(Encoding.UTF8.GetString(ms.ToArray())))
    }

let private handleAgentSocket (ctx: HttpContext) : Task =
    task {
        let raw =
            match ctx.Request.Headers.TryGetValue "Authorization" with
            | true, v when v.Count > 0 && v.[0].StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) -> v.[0].Substring(7).Trim()
            | _ -> ""
        let found =
            if raw = "" || not ctx.WebSockets.IsWebSocketRequest then []
            else query "SELECT id, user_id, machine_name FROM gw_agents WHERE token_hash=@h AND revoked_at IS NULL" [ "h", box (sha256Hex raw) ]
                       (fun r -> (r.GetGuid 0, r.GetGuid 1, r.GetString 2))
        match found with
        | [] -> ctx.Response.StatusCode <- 401
        | (agentId, userId, machine) :: _ ->
            use! ws = ctx.WebSockets.AcceptWebSocketAsync()
            let conn = AgentConn(agentId, userId, machine, ws)
            // one live connection per agent: a reconnect replaces the old one
            match agents.TryGetValue agentId with
            | true, old -> tryAbort old.Socket
            | _ -> ()
            agents[agentId] <- conn
            exec "UPDATE gw_agents SET last_seen=now() WHERE id=@i" [ "i", box agentId ]
            let welcome = JsonObject()
            welcome["type"] <- JsonValue.Create "welcome"
            welcome["agentId"] <- JsonValue.Create(agentId.ToString())
            welcome["sessionKey"] <- JsonValue.Create(Convert.ToBase64String conn.Key)
            welcome["serverTime"] <- JsonValue.Create(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            do! conn.SendAsync(welcome.ToJsonString())
            try
                try
                    let mutable go = true
                    while go && ws.State = WebSocketState.Open do
                        let! m = receiveText ws ctx.RequestAborted
                        match m with
                        | None -> go <- false
                        | Some text ->
                            let node = try JsonNode.Parse text with _ -> null
                            match strOf node "type" with
                            | "apps" ->
                                let arr = (match node["apps"] with | :? JsonArray as a -> (a.DeepClone() :?> JsonArray) | _ -> JsonArray())
                                // identity is assigned by the gateway: instance ids are namespaced to this agent
                                for n in arr do
                                    match n with
                                    | :? JsonObject as o -> o["agent"] <- JsonValue.Create(agentId.ToString())
                                    | _ -> ()
                                conn.Apps <- arr
                            | "result" -> finishJob conn node
                            | "ping" ->
                                exec "UPDATE gw_agents SET last_seen=now() WHERE id=@i" [ "i", box agentId ]
                                do! conn.SendAsync """{"type":"pong"}"""
                            | _ -> ()
                with ex -> printfn "[Gateway] agent %O socket ended: %s" agentId ex.Message
            finally
                (match agents.TryGetValue agentId with
                 | true, c when obj.ReferenceEquals(c, conn) -> agents.TryRemove agentId |> ignore
                 | _ -> ())
                for j in jobs.Values do
                    if j.AgentId = agentId && j.Status = "running" then
                        j.Status <- "failed"
                        j.Error <- "The application connection was lost."
                        j.Done.TrySetResult true |> ignore
    }

// ── MCP server ───────────────────────────────────────────────────────────

let private textResult (text: string) (isError: bool) =
    let o = JsonObject()
    let c = JsonArray()
    let item = JsonObject()
    item["type"] <- JsonValue.Create "text"
    item["text"] <- JsonValue.Create(if text.Length > 200000 then text.Substring(0, 200000) + "\n...[truncated]" else text)
    c.Add item
    o["content"] <- c
    o["isError"] <- JsonValue.Create isError
    o :> JsonNode

let private schema (props: (string * string * string) list) (required: string list) =
    let o = JsonObject()
    o["type"] <- JsonValue.Create "object"
    let p = JsonObject()
    for (name, ty, desc) in props do
        let f = JsonObject()
        f["type"] <- JsonValue.Create ty
        f["description"] <- JsonValue.Create desc
        p[name] <- f
    o["properties"] <- p
    let r = JsonArray()
    for n in required do r.Add(JsonValue.Create n)
    o["required"] <- r
    o

let private toolDef (name: string) (desc: string) (inputSchema: JsonObject) =
    let o = JsonObject()
    o["name"] <- JsonValue.Create name
    o["description"] <- JsonValue.Create desc
    o["inputSchema"] <- inputSchema
    o :> JsonNode

let private mcpTools () : JsonArray =
    let a = JsonArray()
    a.Add(toolDef "djehuti_status" "Show whether any Djehuti Connection Service is online for this account and how many applications are connected." (schema [] []))
    a.Add(toolDef "djehuti_list_apps" "List the Djehuti applications currently running and connected for this account (app id, instance id, machine, tool count). Call this first." (schema [] []))
    a.Add(toolDef "djehuti_list_tools" "List the tools a connected Djehuti application publishes, with JSON input schemas and permission class (read, edit, render, export, control)."
            (schema [ "app", "string", "Application id from djehuti_list_apps"; "instance", "string", "Instance id, only if several instances run" ] [ "app" ]))
    a.Add(toolDef "djehuti_call" "Run one tool of a connected Djehuti application. Long operations return a jobId; poll with djehuti_job."
            (schema [ "app", "string", "Application id"; "tool", "string", "Tool name from djehuti_list_tools"
                      "arguments", "object", "Tool arguments matching its input schema"; "instance", "string", "Instance id, only if several instances run"
                      "wait_seconds", "integer", "Seconds to wait for completion (default 20, max 55)" ] [ "app"; "tool" ]))
    a.Add(toolDef "djehuti_job" "Get the status/result of an operation started with djehuti_call."
            (schema [ "job_id", "string", "Job id"; "wait_seconds", "integer", "Seconds to wait for completion (max 55)" ] [ "job_id" ]))
    a.Add(toolDef "djehuti_job_cancel" "Ask the application to cancel a running operation."
            (schema [ "job_id", "string", "Job id" ] [ "job_id" ]))
    a

let private copySchema (t: JsonNode) (o: JsonObject) =
    match t["inputSchema"] with
    | null -> ()
    | s -> o["inputSchema"] <- s.DeepClone()

let private intArg (args: JsonNode) (k: string) (d: int) =
    match args with
    | :? JsonObject as o ->
        match o.TryGetPropertyValue k with
        | true, v when not (isNull v) -> (try v.GetValue<int>() with _ -> d)
        | _ -> d
    | _ -> d

let private sendCancel (j: Job) : Task =
    task {
        match agents.TryGetValue j.AgentId with
        | true, a ->
            let m = JsonObject()
            m["type"] <- JsonValue.Create "cancel"
            m["id"] <- JsonValue.Create j.Id
            do! a.SendAsync(m.ToJsonString())
        | _ -> ()
    }

let private callTool (g: Grant) (name: string) (args: JsonNode) : Task<JsonNode> =
    task {
        match name with
        | "djehuti_status" ->
            let ags = userAgents g.UserId
            let o = JsonObject()
            o["connectionServicesOnline"] <- JsonValue.Create ags.Length
            o["applicationsConnected"] <- JsonValue.Create(userApps g.UserId |> List.filter (fun (_, n) -> grantAllowsApp g (strOf n "appId")) |> List.length)
            o["permissions"] <- JsonValue.Create(String.Join(",", g.Scopes))
            return textResult (o.ToJsonString()) false
        | "djehuti_list_apps" ->
            let arr = JsonArray()
            for (a, n) in userApps g.UserId do
                let appId = strOf n "appId"
                if grantAllowsApp g appId then
                    let o = JsonObject()
                    o["app"] <- JsonValue.Create appId
                    o["instance"] <- JsonValue.Create(strOf n "instanceId")
                    o["displayName"] <- JsonValue.Create(strOf n "displayName")
                    o["version"] <- JsonValue.Create(strOf n "version")
                    o["machine"] <- JsonValue.Create a.Machine
                    o["toolCount"] <- JsonValue.Create(match n["tools"] with | :? JsonArray as t -> t.Count | _ -> 0)
                    arr.Add o
            return textResult (arr.ToJsonString()) false
        | "djehuti_list_tools" ->
            match resolveApp g (strOf args "app") (strOf args "instance") with
            | Error e -> return textResult e true
            | Ok(_, n) ->
                let arr = JsonArray()
                match n["tools"] with
                | :? JsonArray as ts ->
                    for t in ts do
                        let cls = toolClass t
                        let o = JsonObject()
                        o["name"] <- JsonValue.Create(strOf t "name")
                        o["description"] <- JsonValue.Create(strOf t "description")
                        o["class"] <- JsonValue.Create cls
                        o["allowed"] <- JsonValue.Create(List.contains cls g.Scopes)
                        copySchema t o
                        arr.Add o
                | _ -> ()
                return textResult (arr.ToJsonString()) false
        | "djehuti_call" ->
            let tool = strOf args "tool"
            if isNull tool then return textResult "'tool' is required." true
            else
                let a = (match args with :? JsonObject as o -> (match o["arguments"] with | null -> null | v -> v.DeepClone()) | _ -> null)
                let! r = invoke g (strOf args "app") (strOf args "instance") tool a (intArg args "wait_seconds" 20)
                match r with
                | Error e -> return textResult e true
                | Ok j -> return textResult ((jobJson j).ToJsonString()) (j.Status = "failed")
        | "djehuti_job" ->
            match jobs.TryGetValue(strOf args "job_id" |> fun s -> if isNull s then "" else s) with
            | true, j when j.UserId = g.UserId ->
                do! waitJob j (intArg args "wait_seconds" 0)
                return textResult ((jobJson j).ToJsonString()) (j.Status = "failed")
            | _ -> return textResult "Unknown job." true
        | "djehuti_job_cancel" ->
            match jobs.TryGetValue(strOf args "job_id" |> fun s -> if isNull s then "" else s) with
            | true, j when j.UserId = g.UserId ->
                do! sendCancel j
                return textResult "Cancel requested." false
            | _ -> return textResult "Unknown job." true
        | _ -> return textResult $"Unknown tool '{name}'." true
    }

let private writeJson (ctx: HttpContext) (status: int) (body: string) =
    ctx.Response.StatusCode <- status
    ctx.Response.ContentType <- "application/json"
    ctx.Response.Headers["Cache-Control"] <- "no-store"
    ctx.Response.WriteAsync body

let private bearer (ctx: HttpContext) =
    match ctx.Request.Headers.TryGetValue "Authorization" with
    | true, v when v.Count > 0 && v.[0].StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) -> v.[0].Substring(7).Trim()
    | _ -> ""

let private rpcError (id: JsonNode) (code: int) (msg: string) =
    let o = JsonObject()
    o["jsonrpc"] <- JsonValue.Create "2.0"
    o["id"] <- (if isNull id then null else id.DeepClone())
    let e = JsonObject()
    e["code"] <- JsonValue.Create code
    e["message"] <- JsonValue.Create msg
    o["error"] <- e
    o.ToJsonString()

let private handleMcp (ctx: HttpContext) : Task =
    task {
        if ctx.Request.Method <> "POST" then
            ctx.Response.StatusCode <- 405
            ctx.Response.Headers["Allow"] <- "POST"
        else
            let grant = match bearer ctx with | "" -> None | t -> lookupAccessToken t
            match grant with
            | None ->
                ctx.Response.StatusCode <- 401
                ctx.Response.Headers["WWW-Authenticate"] <-
                    $"Bearer resource_metadata=\"{publicBase ()}/.well-known/oauth-protected-resource\""
            | Some g ->
                use sr = new IO.StreamReader(ctx.Request.Body)
                let! body = sr.ReadToEndAsync()
                let req = try JsonNode.Parse body with _ -> null
                if isNull req || not (req :? JsonObject) then do! writeJson ctx 400 (rpcError null -32700 "Parse error")
                else
                    let id = req["id"]
                    let meth = strOf req "method"
                    let reply (result: JsonNode) =
                        let o = JsonObject()
                        o["jsonrpc"] <- JsonValue.Create "2.0"
                        o["id"] <- id.DeepClone()
                        o["result"] <- result
                        writeJson ctx 200 (o.ToJsonString())
                    if isNull id then ctx.Response.StatusCode <- 202   // notification
                    else
                        match meth with
                        | "initialize" ->
                            let o = JsonObject()
                            o["protocolVersion"] <- JsonValue.Create(match strOf req["params"] "protocolVersion" with | null -> "2025-06-18" | v -> v)
                            let caps = JsonObject()
                            caps["tools"] <- JsonObject()
                            o["capabilities"] <- caps
                            let si = JsonObject()
                            si["name"] <- JsonValue.Create "djehuti-suite-gateway"
                            si["version"] <- JsonValue.Create "1.0"
                            o["serverInfo"] <- si
                            o["instructions"] <- JsonValue.Create "Operate the user's running Djehuti applications (CAD, Engine, Movie, Texture, ...). Start with djehuti_list_apps, then djehuti_list_tools, then djehuti_call."
                            do! reply o
                        | "ping" -> do! reply (JsonObject())
                        | "tools/list" ->
                            let o = JsonObject()
                            o["tools"] <- mcpTools ()
                            do! reply o
                        | "tools/call" ->
                            let p = req["params"]
                            let name = strOf p "name"
                            let a = (match p with :? JsonObject as po -> po["arguments"] | _ -> null)
                            let! res = callTool g name a
                            do! reply res
                        | _ -> do! writeJson ctx 200 (rpcError id -32601 "Method not found")
    }

// ── OAuth 2.1 authorization server (for assistants) ──────────────────────

let private formVal (ctx: HttpContext) (k: string) =
    match ctx.Request.Form.TryGetValue k with
    | true, v -> v.ToString()
    | _ -> ""

let private qv (ctx: HttpContext) (k: string) =
    match ctx.Request.Query.TryGetValue k with
    | true, v -> v.ToString()
    | _ -> ""

let private htmlPage (title: string) (bodyHtml: string) =
    $"""<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{enc title}</title><style>
body{{font-family:system-ui,Segoe UI,sans-serif;background:#0f1218;color:#e6e9ef;margin:0;display:flex;justify-content:center}}
main{{max-width:640px;width:100%%;padding:32px 20px}} h1{{font-size:22px}} .card{{background:#181d27;border:1px solid #2a3140;border-radius:10px;padding:18px;margin:14px 0}}
label{{display:block;margin:6px 0}} input[type=text],input[type=email],input[type=password]{{width:100%%;padding:9px;border-radius:6px;border:1px solid #3a4356;background:#0f1218;color:#e6e9ef;box-sizing:border-box;margin:4px 0 10px}}
button{{background:#3b82f6;color:#fff;border:0;border-radius:6px;padding:10px 18px;font-size:15px;cursor:pointer;margin-right:8px}} button.deny{{background:#3a4356}} button.danger{{background:#b4372f}}
small,.muted{{color:#9aa4b5}} table{{width:100%%;border-collapse:collapse;font-size:14px}} td,th{{text-align:left;padding:6px 4px;border-bottom:1px solid #2a3140}}
.on{{color:#4ade80}} .off{{color:#9aa4b5}} code{{background:#0f1218;padding:2px 5px;border-radius:4px}}
</style></head><body><main>{bodyHtml}</main></body></html>"""

let private loginForm (title: string) =
    htmlPage "Sign in to LagDaemon" $"""<h1>{enc title}</h1><div class="card"><p>Sign in with your LagDaemon account to continue.</p>
<label>Email<input id="e" type="email" autocomplete="username"></label>
<label>Password<input id="p" type="password" autocomplete="current-password"></label>
<button onclick="go()">Sign in</button> <span id="m" class="muted"></span></div>
<script>async function go(){{const r=await fetch('/djehuti/api/auth/login',{{method:'POST',headers:{{'Content-Type':'application/json'}},credentials:'same-origin',body:JSON.stringify({{email:e.value,password:p.value}})}});
if(r.ok)location.reload();else m.textContent='Sign-in failed.';}}</script>"""

let private csrfFor (userId: Guid) (parts: string list) =
    hmacHex (serverSecret ()) (String.Join("|", userId.ToString() :: parts))

let private redirectUrisOf (clientId: string) =
    query "SELECT client_name, redirect_uris FROM gw_clients WHERE client_id=@c" [ "c", box clientId ] (fun r -> (r.GetString 0, JsonSerializer.Deserialize<string list>(r.GetString 1)))
    |> List.tryHead

let private issueTokens (grantId: Guid) (scopes: string) =
    let access = randomToken "dja_"
    let refresh = randomToken "djr_"
    exec "INSERT INTO gw_tokens (token_hash, kind, grant_id, expires_at) VALUES (@h,'access',@g, now() + interval '1 hour')" [ "h", box (sha256Hex access); "g", box grantId ]
    exec "INSERT INTO gw_tokens (token_hash, kind, grant_id, expires_at) VALUES (@h,'refresh',@g, now() + interval '30 days')" [ "h", box (sha256Hex refresh); "g", box grantId ]
    {| access_token = access; token_type = "Bearer"; expires_in = 3600; refresh_token = refresh; scope = scopes |}

let private scopeDescriptions =
    [ "read", "Read and inspect (state, listings, analysis)"
      "edit", "Create and change content in the application"
      "render", "Start renders, simulations and other long-running work"
      "export", "Export files and results"
      "control", "Control the application itself (windows, settings, app-specific actions)" ]

let private handleAuthorize (ctx: HttpContext) : Task =
    task {
        let isPost = ctx.Request.Method = "POST"
        let get k = if isPost then formVal ctx k else qv ctx k
        let clientId, redirectUri, challenge, state = get "client_id", get "redirect_uri", get "code_challenge", get "state"
        let clientInfo = redirectUrisOf clientId
        let plain (status: int) (msg: string) =
            ctx.Response.StatusCode <- status
            ctx.Response.ContentType <- "text/html; charset=utf-8"
            ctx.Response.WriteAsync(htmlPage "Authorization error" $"<h1>Authorization error</h1><p>{enc msg}</p>")
        match clientInfo with
        | None -> do! plain 400 "Unknown client."
        | Some(clientName, uris) when not (List.contains redirectUri uris) -> do! plain 400 "redirect_uri is not registered for this client."
        | Some(clientName, _) ->
            if get "response_type" <> "code" && not isPost then do! plain 400 "Only response_type=code is supported."
            elif challenge = "" || (get "code_challenge_method" <> "S256" && not isPost) then do! plain 400 "PKCE (S256) is required."
            else
                match accountUser ctx with
                | None ->
                    ctx.Response.ContentType <- "text/html; charset=utf-8"
                    ctx.Response.Headers["Cache-Control"] <- "no-store"
                    do! ctx.Response.WriteAsync(loginForm $"Authorize {clientName}")
                | Some(userId, email) ->
                    let csrf = csrfFor userId [ clientId; redirectUri; challenge; state ]
                    if not isPost then
                        let apps = userApps userId |> List.map (fun (_, n) -> strOf n "appId") |> List.distinct
                        let scopeBoxes =
                            scopeDescriptions
                            |> List.map (fun (s, d) -> $"""<label><input type="checkbox" name="scopes" value="{s}" {(if s = "control" then "" else "checked")}> <b>{s}</b> — {enc d}</label>""")
                            |> String.concat ""
                        let appBoxes =
                            if apps.IsEmpty then "<p class=\"muted\">No application is connected right now; access will apply to all your Djehuti applications.</p>"
                            else
                                "<label><input type=\"radio\" name=\"appmode\" value=\"all\" checked> All my Djehuti applications (including ones added later)</label>"
                                + "<label><input type=\"radio\" name=\"appmode\" value=\"some\"> Only:</label>"
                                + (apps |> List.map (fun a -> $"""<label style="margin-left:22px"><input type="checkbox" name="apps" value="{enc a}"> {enc a}</label>""") |> String.concat "")
                        let hidden =
                            [ "client_id", clientId; "redirect_uri", redirectUri; "code_challenge", challenge; "state", state; "csrf", csrf ]
                            |> List.map (fun (k, v) -> $"""<input type="hidden" name="{k}" value="{enc v}">""") |> String.concat ""
                        ctx.Response.ContentType <- "text/html; charset=utf-8"
                        ctx.Response.Headers["Cache-Control"] <- "no-store"
                        do! ctx.Response.WriteAsync(htmlPage "Authorize assistant" $"""<h1>Connect {enc clientName} to your Djehuti applications</h1>
<p class="muted">Signed in as {enc email}. This assistant will be able to operate the applications you choose, with the permissions you tick.
It never sees your passwords or local credentials, and you can revoke it any time from your <a href="/gateway" style="color:#8ab4ff">dashboard</a>.</p>
<form method="post" action="/oauth/authorize">{hidden}
<div class="card"><b>Permissions</b>{scopeBoxes}</div>
<div class="card"><b>Applications</b>{appBoxes}</div>
<button name="decision" value="allow">Authorize</button><button class="deny" name="decision" value="deny">Cancel</button></form>""")
                    elif formVal ctx "csrf" <> csrf then do! plain 400 "Invalid or expired request. Please start again from your assistant."
                    else
                        let sep = if redirectUri.Contains "?" then "&" else "?"
                        let stateQ = if state = "" then "" else "&state=" + Uri.EscapeDataString state
                        if formVal ctx "decision" <> "allow" then
                            ctx.Response.Redirect($"{redirectUri}{sep}error=access_denied{stateQ}")
                        else
                            let scopes =
                                ctx.Request.Form["scopes"] |> Seq.filter (fun s -> List.contains s validClasses) |> Seq.distinct |> List.ofSeq
                            let scopes = if scopes.IsEmpty then [ "read" ] else scopes
                            let apps =
                                if formVal ctx "appmode" = "some" then
                                    let sel = ctx.Request.Form["apps"] |> Seq.filter (fun a -> a <> "" && not (a.Contains ",")) |> List.ofSeq
                                    if sel.IsEmpty then [ "none" ] else sel
                                else [ "*" ]
                            let grantId = Guid.NewGuid()
                            exec "INSERT INTO gw_grants (id, user_id, client_id, client_name, scopes, apps) VALUES (@i,@u,@c,@n,@s,@a)"
                                [ "i", box grantId; "u", box userId; "c", box clientId; "n", box clientName
                                  "s", box (String.Join(" ", scopes)); "a", box (String.Join(",", apps)) ]
                            let code = randomToken "djc_"
                            exec "INSERT INTO gw_codes (code_hash, grant_id, client_id, redirect_uri, code_challenge, expires_at) VALUES (@h,@g,@c,@r,@ch, now() + interval '5 minutes')"
                                [ "h", box (sha256Hex code); "g", box grantId; "c", box clientId; "r", box redirectUri; "ch", box challenge ]
                            ctx.Response.Redirect($"{redirectUri}{sep}code={Uri.EscapeDataString code}{stateQ}")
    }

let private handleToken (ctx: HttpContext) : Task =
    task {
        let! _ = ctx.Request.ReadFormAsync()
        let err (e: string) = writeJson ctx 400 (JsonSerializer.Serialize({| error = e |}, jsonOpts))
        match formVal ctx "grant_type" with
        | "authorization_code" ->
            let code, verifier, clientId, redirectUri = formVal ctx "code", formVal ctx "code_verifier", formVal ctx "client_id", formVal ctx "redirect_uri"
            // single use by construction: the UPDATE only succeeds once
            let rows =
                query "UPDATE gw_codes SET used=TRUE WHERE code_hash=@h AND used=FALSE AND expires_at>now() RETURNING grant_id, client_id, redirect_uri, code_challenge"
                    [ "h", box (sha256Hex code) ] (fun r -> (r.GetGuid 0, r.GetString 1, r.GetString 2, r.GetString 3))
            match rows with
            | (grantId, cid, ruri, challenge) :: _ when cid = clientId && ruri = redirectUri && verifier <> "" && b64url (SHA256.HashData(Encoding.ASCII.GetBytes verifier)) = challenge ->
                let scopes = query "SELECT scopes FROM gw_grants WHERE id=@g AND revoked_at IS NULL" [ "g", box grantId ] (fun r -> r.GetString 0)
                match scopes with
                | s :: _ -> do! writeJson ctx 200 (JsonSerializer.Serialize(issueTokens grantId s, jsonOpts))
                | [] -> do! err "invalid_grant"
            | _ -> do! err "invalid_grant"
        | "refresh_token" ->
            let rt = formVal ctx "refresh_token"
            // rotation: the old refresh token is revoked as it is used
            let rows =
                query """UPDATE gw_tokens t SET revoked_at=now() FROM gw_grants g
                         WHERE t.token_hash=@h AND t.kind='refresh' AND t.revoked_at IS NULL AND t.expires_at>now() AND g.id=t.grant_id AND g.revoked_at IS NULL
                         RETURNING t.grant_id, g.scopes"""
                    [ "h", box (sha256Hex rt) ] (fun r -> (r.GetGuid 0, r.GetString 1))
            match rows with
            | (grantId, s) :: _ -> do! writeJson ctx 200 (JsonSerializer.Serialize(issueTokens grantId s, jsonOpts))
            | [] -> do! err "invalid_grant"
        | _ -> do! err "unsupported_grant_type"
    }

let private handleRegister (ctx: HttpContext) : Task =
    task {
        use sr = new IO.StreamReader(ctx.Request.Body)
        let! body = sr.ReadToEndAsync()
        let j = try JsonNode.Parse body with _ -> null
        let uris =
            match j with
            | :? JsonObject as o ->
                match o["redirect_uris"] with
                | :? JsonArray as a -> a |> Seq.map (fun n -> n.GetValue<string>()) |> List.ofSeq
                | _ -> []
            | _ -> []
        let okUri (u: string) =
            match Uri.TryCreate(u, UriKind.Absolute) with
            | true, p ->
                u.Length < 400 && not (p.Scheme = "javascript" || p.Scheme = "data" || p.Scheme = "file")
                && (p.Scheme <> "http" || p.Host = "127.0.0.1" || p.Host = "localhost" || p.Host = "[::1]") && p.Fragment = ""
            | _ -> false
        if uris.IsEmpty || uris.Length > 10 || not (List.forall okUri uris) then
            do! writeJson ctx 400 """{"error":"invalid_redirect_uri"}"""
        else
            let name = (match strOf j "client_name" with | null | "" -> "AI assistant" | n -> (if n.Length > 80 then n.Substring(0, 80) else n))
            let clientId = "djc_" + b64url (RandomNumberGenerator.GetBytes 18)
            exec "INSERT INTO gw_clients (client_id, client_name, redirect_uris) VALUES (@i,@n,@r)" [ "i", box clientId; "n", box name; "r", box (JsonSerializer.Serialize uris) ]
            let resp =
                {| client_id = clientId
                   client_name = name
                   redirect_uris = uris
                   token_endpoint_auth_method = "none"
                   grant_types = [ "authorization_code"; "refresh_token" ]
                   response_types = [ "code" ] |}
            do! writeJson ctx 201 (JsonSerializer.Serialize(resp, jsonOpts))
    }

// ── Dashboard + agent management ─────────────────────────────────────────

let private dashboardPage () =
    htmlPage "Djehuti connections" """<h1>Djehuti connections</h1>
<div id="root" class="muted">Loading…</div>
<script>
const esc=s=>String(s??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
async function load(){const r=await fetch('/gateway/api/state',{credentials:'same-origin'});
if(r.status==401){root.innerHTML='<p>Please sign in on <a style="color:#8ab4ff" href="/">lagdaemon.com</a> first, then reload this page.</p>';return;}
const s=await r.json();
let h='<div class="card"><b>Computers (Connection Service)</b><table><tr><th>Computer</th><th>Status</th><th>Last seen</th><th></th></tr>';
for(const a of s.agents)h+=`<tr><td>${esc(a.machine)}</td><td class="${a.online?'on':'off'}">${a.online?'online':'offline'}</td><td>${esc(a.lastSeen||'')}</td><td>${a.revoked?'revoked':`<button class="danger" onclick="rev('agent','${a.id}')">Revoke</button>`}</td></tr>`;
h+='</table></div><div class="card"><b>Running applications</b><table><tr><th>App</th><th>Computer</th><th>Tools</th></tr>';
for(const a of s.apps)h+=`<tr><td>${esc(a.displayName||a.app)}</td><td>${esc(a.machine)}</td><td>${a.tools}</td></tr>`;
if(!s.apps.length)h+='<tr><td colspan=3 class="muted">None connected. Start a Djehuti app and choose Connect to LagDaemon.</td></tr>';
h+='</table></div><div class="card"><b>Authorized assistants</b><table><tr><th>Assistant</th><th>Permissions</th><th>Apps</th><th></th></tr>';
for(const g of s.grants)h+=`<tr><td>${esc(g.client)}</td><td>${esc(g.scopes)}</td><td>${esc(g.apps)}</td><td>${g.revoked?'revoked':`<button class="danger" onclick="rev('grant','${g.id}')">Revoke</button>`}</td></tr>`;
if(!s.grants.length)h+='<tr><td colspan=4 class="muted">No assistants authorized yet.</td></tr>';
h+='</table></div><div class="card"><b>Recent activity</b><table><tr><th>Time</th><th>App</th><th>Tool</th><th>Result</th></tr>';
for(const e of s.audit)h+=`<tr><td>${esc(e.at)}</td><td>${esc(e.app)}</td><td>${esc(e.tool)}</td><td>${esc(e.status)}</td></tr>`;
root.innerHTML=h+'</table></div><p class="muted">MCP endpoint for your assistant: <code>https://lagdaemon.com/mcp</code></p>';}
async function rev(kind,id){if(!confirm('Revoke this '+kind+'?'))return;await fetch('/gateway/api/revoke-'+kind,{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({id})});load();}
load();setInterval(load,15000);
</script>"""

let private handleState (ctx: HttpContext) : Task =
    task {
        match accountUser ctx with
        | None -> do! writeJson ctx 401 """{"error":"unauthorized"}"""
        | Some(userId, _) ->
            let ags =
                query "SELECT id, machine_name, last_seen, revoked_at FROM gw_agents WHERE user_id=@u ORDER BY created_at DESC LIMIT 50" [ "u", box userId ]
                    (fun r -> {| id = r.GetGuid 0; machine = r.GetString 1; online = agents.ContainsKey(r.GetGuid 0)
                                 lastSeen = (if r.IsDBNull 2 then "" else r.GetDateTime(2).ToString("u")); revoked = not (r.IsDBNull 3) |})
            let apps =
                userApps userId |> List.map (fun (a, n) ->
                    {| app = strOf n "appId"; displayName = strOf n "displayName"; machine = a.Machine
                       tools = (match n["tools"] with | :? JsonArray as t -> t.Count | _ -> 0) |})
            let grants =
                query "SELECT id, client_name, scopes, apps, revoked_at FROM gw_grants WHERE user_id=@u ORDER BY created_at DESC LIMIT 50" [ "u", box userId ]
                    (fun r -> {| id = r.GetGuid 0; client = r.GetString 1; scopes = r.GetString 2; apps = r.GetString 3; revoked = not (r.IsDBNull 4) |})
            let au =
                query "SELECT at, app_id, tool, status FROM gw_audit WHERE user_id=@u ORDER BY at DESC LIMIT 25" [ "u", box userId ]
                    (fun r -> {| at = r.GetDateTime(0).ToString("u"); app = (if r.IsDBNull 1 then "" else r.GetString 1); tool = (if r.IsDBNull 2 then "" else r.GetString 2)
                                 status = (if r.IsDBNull 3 then "" else r.GetString 3) |})
            do! writeJson ctx 200 (JsonSerializer.Serialize({| agents = ags; apps = apps; grants = grants; audit = au |}, jsonOpts))
    }

let private disconnectIfOwned (userId: Guid) (id: Guid) =
    match agents.TryGetValue id with
    | true, a when a.UserId = userId -> disconnectAgent id
    | _ -> ()

let private handleRevoke (kind: string) (ctx: HttpContext) : Task =
    task {
        match accountUser ctx with
        | None -> do! writeJson ctx 401 """{"error":"unauthorized"}"""
        | Some(userId, _) ->
            if not (ctx.Request.ContentType |> fun c -> not (isNull c) && c.StartsWith "application/json") then
                do! writeJson ctx 415 """{"error":"json required"}"""
            else
                use sr = new IO.StreamReader(ctx.Request.Body)
                let! body = sr.ReadToEndAsync()
                match Guid.TryParse(strOf (JsonNode.Parse body) "id") with
                | true, id ->
                    if kind = "agent" then
                        exec "UPDATE gw_agents SET revoked_at=now() WHERE id=@i AND user_id=@u AND revoked_at IS NULL" [ "i", box id; "u", box userId ]
                        disconnectIfOwned userId id
                    else
                        exec "UPDATE gw_grants SET revoked_at=now() WHERE id=@i AND user_id=@u AND revoked_at IS NULL" [ "i", box id; "u", box userId ]
                        exec "UPDATE gw_tokens SET revoked_at=now() WHERE grant_id=@i AND revoked_at IS NULL AND EXISTS (SELECT 1 FROM gw_grants g WHERE g.id=@i AND g.user_id=@u)" [ "i", box id; "u", box userId ]
                    do! writeJson ctx 200 """{"ok":true}"""
                | _ -> do! writeJson ctx 400 """{"error":"bad id"}"""
    }

// POST /api/gateway/agents/enroll  (account JWT from the desktop PKCE sign-in)  -> agent token, shown once
let private handleEnroll (ctx: HttpContext) : Task =
    task {
        match accountUser ctx with
        | None -> do! writeJson ctx 401 """{"error":"unauthorized"}"""
        | Some(userId, _) ->
            use sr = new IO.StreamReader(ctx.Request.Body)
            let! body = sr.ReadToEndAsync()
            let j = try JsonNode.Parse body with _ -> null
            let machine = (match strOf j "machineName" with | null | "" -> "Unnamed computer" | m -> (if m.Length > 80 then m.Substring(0, 80) else m))
            let existing = query "SELECT count(*) FROM gw_agents WHERE user_id=@u AND revoked_at IS NULL" [ "u", box userId ] (fun r -> r.GetInt64 0) |> List.head
            if existing >= 20L then do! writeJson ctx 429 """{"error":"too many connected computers; revoke one first"}"""
            else
                let token = randomToken "dgt_"
                let id = Guid.NewGuid()
                exec "INSERT INTO gw_agents (id, user_id, machine_name, token_hash) VALUES (@i,@u,@m,@h)" [ "i", box id; "u", box userId; "m", box machine; "h", box (sha256Hex token) ]
                do! writeJson ctx 200 (JsonSerializer.Serialize({| agentId = id; agentToken = token; wsUrl = (publicBase ()).Replace("https://", "wss://").Replace("http://", "ws://") + "/gateway/agent"
                                                                   mcpUrl = publicBase () + "/mcp"; dashboardUrl = publicBase () + "/gateway" |}, jsonOpts))
    }

// ── Route registration ───────────────────────────────────────────────────

let mapEndpoints (app: WebApplication) =
    let asyncRun (h: HttpContext -> Task) = Func<HttpContext, Task>(h)
    let html (page: unit -> string) =
        asyncRun (fun ctx ->
            ctx.Response.ContentType <- "text/html; charset=utf-8"
            ctx.Response.Headers["Cache-Control"] <- "no-store"
            ctx.Response.WriteAsync(page ()))
    let both (path: string) (h: HttpContext -> Task) = app.Map(path, asyncRun h) |> ignore
    app.Map("/mcp", asyncRun handleMcp) |> ignore
    app.MapGet("/.well-known/oauth-protected-resource", asyncRun (fun ctx ->
        writeJson ctx 200 (JsonSerializer.Serialize({| resource = publicBase () + "/mcp"; authorization_servers = [ publicBase () ]
                                                       scopes_supported = validClasses; bearer_methods_supported = [ "header" ] |}, jsonOpts)))) |> ignore
    app.MapGet("/.well-known/oauth-protected-resource/mcp", asyncRun (fun ctx ->
        writeJson ctx 200 (JsonSerializer.Serialize({| resource = publicBase () + "/mcp"; authorization_servers = [ publicBase () ]
                                                       scopes_supported = validClasses; bearer_methods_supported = [ "header" ] |}, jsonOpts)))) |> ignore
    app.MapGet("/.well-known/oauth-authorization-server", asyncRun (fun ctx ->
        let b = publicBase ()
        writeJson ctx 200 (JsonSerializer.Serialize({| issuer = b; authorization_endpoint = b + "/oauth/authorize"; token_endpoint = b + "/oauth/token"
                                                       registration_endpoint = b + "/oauth/register"; response_types_supported = [ "code" ]
                                                       grant_types_supported = [ "authorization_code"; "refresh_token" ]
                                                       code_challenge_methods_supported = [ "S256" ]; token_endpoint_auth_methods_supported = [ "none" ]
                                                       scopes_supported = validClasses |}, jsonOpts)))) |> ignore
    app.MapPost("/oauth/register", asyncRun handleRegister) |> ignore
    app.MapGet("/oauth/authorize", asyncRun handleAuthorize) |> ignore
    app.MapPost("/oauth/authorize", asyncRun handleAuthorize) |> ignore
    app.MapPost("/oauth/token", asyncRun handleToken) |> ignore
    app.MapGet("/gateway", html dashboardPage) |> ignore
    app.MapGet("/gateway/api/state", asyncRun handleState) |> ignore
    app.MapPost("/gateway/api/revoke-agent", asyncRun (handleRevoke "agent")) |> ignore
    app.MapPost("/gateway/api/revoke-grant", asyncRun (handleRevoke "grant")) |> ignore
    app.Map("/gateway/agent", asyncRun handleAgentSocket) |> ignore
    app.MapPost("/api/gateway/agents/enroll", asyncRun handleEnroll) |> ignore
    ignore both
