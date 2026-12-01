using MySqlConnector;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

string root = args.Length > 0 ? Path.GetFullPath(args[0]) : Directory.GetCurrentDirectory();
string apiAssembly = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(root,"UnityGameAPI/bin/Debug/net10.0/UnityGameAPI.dll");
using var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"UnityGameAPI/appsettings.Local.json")));
var connection = new MySqlConnectionStringBuilder(config.RootElement.GetProperty("ConnectionStrings").GetProperty("GameDatabase").GetString()!) { Database="", ConnectionTimeout=3 };
string database="codex_offline_tests_"+Guid.NewGuid().ToString("N")[..12];
bool created=false;
Process? api=null;
var serverLogs=new StringBuilder();
int passed=0;
await using var admin=new MySqlConnection(connection.ConnectionString);
try
{
    await admin.OpenAsync();
    await Sql(admin,$"CREATE DATABASE `{database}`;");created=true;
    connection.Database=database;
    await using var db=new MySqlConnection(connection.ConnectionString);await db.OpenAsync();
    await Sql(db,"""
        CREATE TABLE players(id BIGINT PRIMARY KEY,display_name VARCHAR(64) NOT NULL);
        CREATE TABLE player_checkpoints(player_id BIGINT PRIMARY KEY,revision BIGINT NOT NULL,run_id CHAR(36) NOT NULL,save_json JSON NOT NULL,updated_at DATETIME(6) NOT NULL,FOREIGN KEY(player_id) REFERENCES players(id));
        CREATE TABLE game_results(id BIGINT AUTO_INCREMENT PRIMARY KEY,player_id BIGINT NOT NULL,run_id CHAR(36) NOT NULL,level INT NOT NULL,score INT NOT NULL,achieved_at DATETIME NOT NULL,UNIQUE(player_id,run_id),FOREIGN KEY(player_id) REFERENCES players(id));
        CREATE VIEW v_leaderboard AS SELECT ROW_NUMBER() OVER(ORDER BY r.score DESC,r.level DESC,r.id) AS `rank`,p.display_name AS `name`,r.level,r.score FROM game_results r JOIN players p ON p.id=r.player_id LIMIT 10;
        INSERT INTO players VALUES(10,'Offline Test'),(11,'Legacy Test'),(12,'Concurrent Test');
        """);
    var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
    string address=$"http://127.0.0.1:{port}";
    var start=new ProcessStartInfo("dotnet") { WorkingDirectory=Path.Combine(root,"UnityGameAPI"),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
    start.ArgumentList.Add(apiAssembly);
    start.Environment["ConnectionStrings__GameDatabase"]=connection.ConnectionString;
    start.Environment["ASPNETCORE_URLS"]=address;
    api=Process.Start(start)!;
    api.OutputDataReceived+=(_,e)=>{if(e.Data!=null)lock(serverLogs)serverLogs.AppendLine(e.Data);};
    api.ErrorDataReceived+=(_,e)=>{if(e.Data!=null)lock(serverLogs)serverLogs.AppendLine(e.Data);};
    api.BeginOutputReadLine();api.BeginErrorReadLine();
    using var http=new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(8)};
    bool started=false;
    for(int attempt=0;attempt<40;attempt++)
    {
        if(api.HasExited)throw new Exception("API exited before listening: "+serverLogs);
        try { using var response=await http.GetAsync("/api/leaderboard");started=true;break; } catch(HttpRequestException) { await Task.Delay(250); }
    }
    Check(started,"API starts with configurable URL and DB connection");
    var emptyLeaderboard=await http.GetFromJsonAsync<JsonElement>("/api/leaderboard");
    Check(emptyLeaderboard.GetProperty("attempts").GetArrayLength()==0,"leaderboard is empty when no player has a result");
    var empty=await http.GetFromJsonAsync<JsonElement>("/api/players/10/save");
    Check(empty.GetProperty("revision").GetInt64()==0&&empty.GetProperty("saveData").ValueKind==JsonValueKind.Null,"empty cloud slot returns revision zero");
    string run=Guid.NewGuid().ToString("D"),operation=Guid.NewGuid().ToString("D");
    var data=Save(run,123);
    var body=new{schemaVersion=1,expectedRevision=0,operationId=operation,saveData=data};
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",body))
    {
        var ack=await response.Content.ReadFromJsonAsync<JsonElement>();
        Check(response.StatusCode==HttpStatusCode.OK&&ack.GetProperty("revision").GetInt64()==1&&ack.GetProperty("operationId").GetString()==operation,"PUT checkpoint returns revision and operation ID");
    }
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",body))
    {
        var ack=await response.Content.ReadFromJsonAsync<JsonElement>();
        Check(response.StatusCode==HttpStatusCode.OK&&ack.GetProperty("revision").GetInt64()==1,"lost-response retry does not increment revision");
    }
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",new{schemaVersion=1,expectedRevision=0,operationId=operation,saveData=Save(run,999)}))
        Check(response.StatusCode==HttpStatusCode.Conflict,"reused operation with different data is rejected");
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",new{schemaVersion=1,expectedRevision=0,operationId=Guid.NewGuid(),saveData=data}))
        Check(response.StatusCode==HttpStatusCode.Conflict,"stale revision cannot overwrite checkpoint");
    using(var response=await http.PutAsJsonAsync("/api/players/999/save",body))
        Check(response.StatusCode==HttpStatusCode.NotFound,"unknown player rejected");
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",new{schemaVersion=1,expectedRevision=1,operationId=Guid.NewGuid(),saveData=Save(run,-5)}))
        Check(response.StatusCode==HttpStatusCode.BadRequest,"invalid gameplay data rejected");
    var result=new{playerId=10,runId=run,level=4,score=123};
    using(var response=await http.PostAsJsonAsync("/api/scores",result))Check(response.StatusCode==HttpStatusCode.Created,"offline result uploads");
    using(var response=await http.PostAsJsonAsync("/api/scores",result))Check(response.StatusCode==HttpStatusCode.OK,"duplicate final result is idempotent");
    using(var response=await http.PostAsJsonAsync("/api/scores",new{playerId=10,runId=run,level=4,score=999}))Check(response.StatusCode==HttpStatusCode.Conflict,"conflicting final result is rejected");
    using(var response=await http.PutAsJsonAsync("/api/players/10/save",body))Check(response.StatusCode==HttpStatusCode.OK,"retry acknowledgement remains valid after run completion");
    var completed=await http.GetFromJsonAsync<JsonElement>("/api/players/10/save");
    Check(completed.GetProperty("isCompleted").GetBoolean()&&completed.GetProperty("saveData").GetProperty("score").GetInt32()==123,"GET unwraps checkpoint and marks completed run");
    string legacyRun=Guid.NewGuid().ToString("D");
    await using(var insert=new MySqlCommand("INSERT INTO player_checkpoints VALUES(11,7,@run,@json,UTC_TIMESTAMP(6));",db))
    {insert.Parameters.AddWithValue("@run",legacyRun);insert.Parameters.AddWithValue("@json",JsonSerializer.Serialize(Save(legacyRun,77)));await insert.ExecuteNonQueryAsync();}
    var legacy=await http.GetFromJsonAsync<JsonElement>("/api/players/11/save");
    Check(legacy.GetProperty("revision").GetInt64()==7&&legacy.GetProperty("saveData").GetProperty("score").GetInt32()==77,"legacy unwrapped saves remain readable");
    using(var response=await http.PutAsJsonAsync("/api/players/11/save",new{schemaVersion=1,expectedRevision=7,operationId=Guid.NewGuid(),saveData=Save(legacyRun,88)}))
        Check(response.StatusCode==HttpStatusCode.OK,"legacy save upgrades without a schema migration");
    var concurrent=await Task.WhenAll(Enumerable.Range(0,2).Select(i=>http.PutAsJsonAsync("/api/players/12/save",new{schemaVersion=1,expectedRevision=0,operationId=Guid.NewGuid(),saveData=Save(Guid.NewGuid().ToString("D"),i+1)})));
    Check(concurrent.Count(r=>r.StatusCode==HttpStatusCode.OK)==1&&concurrent.Count(r=>r.StatusCode==HttpStatusCode.Conflict)==1,"concurrent writers allow only one revision winner");
    foreach(var response in concurrent)response.Dispose();
    var leaderboard=await http.GetFromJsonAsync<JsonElement>("/api/leaderboard");
    Check(leaderboard.GetProperty("attempts").GetArrayLength()==1&&leaderboard.GetProperty("attempts")[0].GetProperty("score").GetInt32()==123,"leaderboard shows uploaded result without duplicates");
    Check(leaderboard.GetProperty("attempts")[0].GetProperty("playerId").GetInt64()==10,"leaderboard identifies the current player by ID");
    for(int i=0;i<25;i++)
    {
        using var response=await http.PostAsJsonAsync("/api/scores",new{playerId=11,runId=Guid.NewGuid(),level=5,score=1000+i});
        if(!response.IsSuccessStatusCode)throw new Exception("Cannot seed extended leaderboard");
    }
    foreach(var extra in new[]{(Level:9,Score:1024),(Level:9,Score:1024),(Level:99,Score:1000)})
    {
        using var response=await http.PostAsJsonAsync("/api/scores",new{playerId=11,runId=Guid.NewGuid(),level=extra.Level,score=extra.Score});
        if(!response.IsSuccessStatusCode)throw new Exception("Cannot seed personal-best ties");
    }
    var personalBest=(await http.GetFromJsonAsync<JsonElement>("/api/leaderboard")).GetProperty("attempts");
    Check(personalBest.GetArrayLength()==2&&personalBest[1].GetProperty("playerId").GetInt64()==10,"leaderboard returns one row per player when fewer than 10 have results");
    Check(personalBest[0].GetProperty("playerId").GetInt64()==11&&personalBest[0].GetProperty("score").GetInt32()==1024&&personalBest[0].GetProperty("level").GetInt32()==9,"personal best keeps score and level from the same highest-ranked run");
    for(int i=0;i<12;i++)
    {
        await using(var insert=new MySqlCommand("INSERT INTO players(id,display_name) VALUES(@id,@name);",db))
        {
            insert.Parameters.AddWithValue("@id",20+i);
            insert.Parameters.AddWithValue("@name","Top Player "+i);
            await insert.ExecuteNonQueryAsync();
        }
        using var response=await http.PostAsJsonAsync("/api/scores",new{playerId=20+i,runId=Guid.NewGuid(),level=5,score=2000+i});
        if(!response.IsSuccessStatusCode)throw new Exception("Cannot seed top 10 players");
    }
    foreach(var extra in new[]{(Player:31,Level:9),(Player:30,Level:7),(Player:29,Level:7)})
    {
        using var response=await http.PostAsJsonAsync("/api/scores",new{playerId=extra.Player,runId=Guid.NewGuid(),level=extra.Level,score=2011});
        if(!response.IsSuccessStatusCode)throw new Exception("Cannot seed leaderboard ties");
    }
    var top=(await http.GetFromJsonAsync<JsonElement>("/api/leaderboard")).GetProperty("attempts").EnumerateArray().ToArray();
    Check(top.Length==10,"leaderboard returns at most 10 players");
    Check(top.Select(entry=>entry.GetProperty("playerId").GetInt64()).Distinct().Count()==10,"multiple runs never consume multiple top 10 slots for one player");
    Check(top.Select(entry=>entry.GetProperty("playerId").GetInt64()).SequenceEqual(new long[]{31,30,29,28,27,26,25,24,23,22}),"top 10 orders by score, then level, then result ID and excludes lower-ranked players");
    Check(top.Select(entry=>entry.GetProperty("rank").GetInt32()).SequenceEqual(Enumerable.Range(1,10)),"top 10 ranks are consecutive from 1 to 10");
    Check(top[0].GetProperty("score").GetInt32()==2011&&top[0].GetProperty("level").GetInt32()==9,"top player displays the best run's score and level");
    Console.WriteLine($"{passed} live HTTP/MySQL integration checks passed.");
}
finally
{
    if(api!=null&&!api.HasExited){api.Kill(true);await api.WaitForExitAsync();}api?.Dispose();
    if(created&&database.StartsWith("codex_offline_tests_")&&database.Length==32)
        await Sql(admin,$"DROP DATABASE `{database}`;");
}
void Check(bool condition,string message){if(!condition)throw new Exception(message);passed++;Console.WriteLine("PASS "+message);}
static async Task Sql(MySqlConnection connection,string sql){await using var command=new MySqlCommand(sql,connection);await command.ExecuteNonQueryAsync();}
static object Save(string run,int score)=>new{runId=run,playerX=1.5,playerY=-2.5,health=80,deathCount=1,respawnSecondsRemaining=0,score,nextWaveNumber=3,totalXPHundredths=4500,bonusXPPercent=5,coreHealth=900,turrets=new[]{new{turretId="north",currentHealth=120,damagePerTick=10,attackRange=8,attackSpeedPoints=5}}};
