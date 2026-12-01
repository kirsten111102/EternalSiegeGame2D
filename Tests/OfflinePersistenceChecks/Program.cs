using System.Text.Json;
using UnityEngine;
using UnityEngine.Networking;

static class Tests
{
    static int passed;
    static FakeServer server;
    static CloudSaveClient Reset(bool clear=true)
    {
        Runner.Reset();
        if(clear)
        {
            ServerConfig.ProfileDirectory=Path.Combine(Path.GetTempPath(),"EternalSiege-Tests",Guid.NewGuid().ToString("N"));
            PlayerPrefs.Values.Clear();
            TestScene.Objects.Clear();
            Time.unscaledTime = 0;
            server=new FakeServer();
            UnityWebRequest.Handler=server.Handle;
        }
        return CloudSaveClient.Instance;
    }
    static SaveData Checkpoint(CloudSaveClient client,int score=100) => new()
    {
        runId=client.RunId, playerX=1.5f, playerY=-2.5f,health=80,deathCount=2,
        respawnSecondsRemaining=1.25f,score=score,nextWaveNumber=3,totalXPHundredths=4500,
        bonusXPPercent=5,coreHealth=900,
        turrets=new[]{new TurretSaveData{turretId="north",currentHealth=120,damagePerTick=12,attackRange=8,attackSpeedPoints=5}}
    };
    static void Assert(bool value,string reason) { if(!value)throw new Exception(reason); }
    static LocalSaveState Disk(CloudSaveClient client)=>new LocalSaveStore(client.LocalSavePath).State;
    static void Test(string name,Action body)
    {
        body();passed++;Console.WriteLine("PASS "+name);
    }
    static void Main()
    {
        Test("first launch offline can start without HTTP",()=>
        {
            var c=Reset();server.Offline=true;bool ready=false;c.BeginNewRun(ok=>ready=ok);
            Assert(ready&&c.IsReady&&c.CanChangeScene&&server.Requests==0,"start waited for network");
        });
        Test("offline Load falls back after a failed server request with exact gameplay data",()=>
        {
            var c=Reset();server.Offline=true;c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));
            var restarted=Reset(false);SaveData loaded=null;restarted.LoadGame(d=>loaded=d);
            Assert(loaded?.score==100&&loaded.health==80&&loaded.deathCount==2&&loaded.turrets[0].damagePerTick==12,"checkpoint lost");
            Assert(server.Requests==1&&Disk(c).dirty,"Load did not probe server or lost pending local changes");
        });
        Test("offline sync failure preserves checkpoint and queue",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));server.Offline=true;Runner.Sync(c);
            Assert(c.HasLocalSave&&Disk(c).dirty&&Disk(c).serverRevision==-1,"failed sync changed local");
        });
        Test("reconnect uploads local and records server acknowledgement",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));Runner.Sync(c);
            Assert(server.Revision==1&&!Disk(c).dirty&&Disk(c).upload==null&&c.Revision==1,"upload not acknowledged");
        });
        Test("lost PUT response retries identical operation after restart",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));server.LoseNextAck=true;Runner.Sync(c);
            string original=server.LastBody;
            Assert(Disk(c).upload!=null&&server.Revision==1,"uncertain upload not durable");
            c=Reset(false);Runner.Sync(c);
            Assert(server.Revision==1&&!Disk(c).dirty&&server.LastBody==original,"retry was duplicated or changed");
        });
        Test("new save during PUT is not cleared by old acknowledgement",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c,100));
            server.OnPut=()=>c.SaveGame(Checkpoint(c,200));Runner.Sync(c);
            Assert(Disk(c).dirty&&Disk(c).checkpoint.score==200&&server.Data.score==100,"newer save overwritten");
            Runner.Sync(c);Assert(server.Data.score==200&&server.Revision==2&&!Disk(c).dirty,"newer save not sent");
        });
        Test("multiple offline results survive restart and update leaderboard once each",()=>
        {
            var c=Reset();server.Offline=true;c.BeginNewRun(_=>{});c.SubmitResult(3,100);c.SubmitResult(3,100);
            c.BeginNewRun(_=>{});c.SubmitResult(4,200);
            Assert(c.CanChangeScene&&c.PendingScoreCount==2,"queue blocked new runs or lost score");
            c=Reset(false);server.Offline=false;int events=0;CloudSaveClient.ScoreUploaded+=()=>events++;
            Runner.Sync(c);Assert(server.Results.Count==2&&c.PendingScoreCount==0&&events==2,"results not retried");
        });
        Test("Save automatically reconciles a stale revision and still uploads unrelated results",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));Runner.Sync(c);
            server.Revision++;c.SaveGame(Checkpoint(c,250));
            c.BeginNewRun(_=>{});c.SubmitResult(4,500);Runner.Sync(c);
            Assert(!Disk(c).conflict&&server.Data.score==250&&Disk(c).checkpoint.score==250&&server.Results.Count==1,"automatic save reconciliation failed");
        });
        Test("first offline checkpoint uploads over an existing cloud slot automatically",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});server.Data=Checkpoint(c,25);server.Revision=4;
            c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c,250));Runner.Sync(c);
            Assert(!Disk(c).conflict&&server.Data.score==250&&server.Revision==5,"reconnection required a manual action");
            Assert(Directory.GetFiles(ServerConfig.ProfileDirectory,"cloud-before-replace-*.json").Length==1,"old cloud save not backed up");
        });
        Test("explicit cloud load preserves local backup and can subsequently load offline",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c,100));Runner.Sync(c);
            server.Data.score=700;server.Revision++;SaveData loaded=null;c.LoadCloudGame(d=>loaded=d);
            Assert(loaded?.score==700&&Disk(c).checkpoint.score==700,"cloud load failed");
            Assert(Directory.GetFiles(ServerConfig.ProfileDirectory,"local-before-cloud-*.json").Length==1,"local replacement has no backup");
            server.Offline=true;c=Reset(false);c.LoadGame(d=>loaded=d);Assert(loaded.score==700,"cloud not cached locally");
        });
        Test("failed cloud download falls back to local",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));server.Offline=true;SaveData data=null;
            c.LoadCloudGame(d=>data=d);Assert(data?.score==100&&!c.LoadingCloud,"no offline fallback");
        });
        Test("corrupted primary recovers backup",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c,100));c.SaveGame(Checkpoint(c,200));
            File.WriteAllText(c.LocalSavePath,"{broken");c=Reset(false);
            Assert(c.HasLocalSave&&Disk(c).checkpoint.score==100,"backup not recovered");
        });
        Test("invalid save does not overwrite a valid checkpoint",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));var bad=Checkpoint(c);bad.coreHealth=float.NaN;c.SaveGame(bad);
            Assert(Disk(c).checkpoint.score==100&&Disk(c).checkpoint.coreHealth==900,"invalid save accepted");
        });
        Test("completed runs cannot be continued from a local checkpoint",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));c.SubmitResult(3,100);c=Reset(false);
            Assert(!c.HasLocalSave&&c.PendingScoreCount==1,"completed checkpoint resurrected");
        });
        Test("pending score PlayerPrefs migration preserves result",()=>
        {
            Reset();var score=new ScoreRequest{playerId=10,runId=Guid.NewGuid().ToString("D"),level=2,score=42};
            PlayerPrefs.SetString("eternal_siege.pending_score.v1.http://test/api.10",JsonUtility.ToJson(score));var c=Reset(false);
            Assert(c.PendingScoreCount==1&&PlayerPrefs.Values.Count==0,"old outbox was lost");
        });
        Test("offline leaderboard replaces all online rows with only the player's best",()=>
        {
            var c=Reset();c.RecordPersonalScore(4,250);var network=new NetworkManager();LeaderboardResponse shown=null;string error=null;
            network.LeaderboardLoaded+=r=>shown=r;network.LeaderboardFailed+=e=>error=e;
            network.LoadLeaderboard();Assert(shown?.attempts.Length==2&&!network.IsLocalOnly,"live leaderboard failed");
            server.Offline=true;shown=null;network.LoadLeaderboard();
            Assert(shown?.attempts.Length==1&&shown.attempts[0].playerId==10&&shown.attempts[0].score==250&&network.IsLocalOnly&&error!=null,"offline leaderboard leaked other players");
        });
        Test("Unity field-only serialization preserves optional payload absence",()=>
        {
            var state=LocalSaveStore.Clone(new LocalSaveState());
            Assert(state.checkpoint==null&&state.upload==null&&state.serverRevision==-1,"optional objects materialized");
            Assert(!JsonUtility.ToJson(state).Contains("\"checkpoint\":"),"test serializer must serialize fields only");
        });
        Test("completed cloud run cannot resurrect its older local checkpoint",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));Runner.Sync(c);
            server.Results[c.RunId]=new ScoreRequest{playerId=10,runId=c.RunId,level=3,score=100};
            SaveData loaded=null;c.LoadCloudGame(d=>loaded=d);
            Assert(loaded==null&&!c.HasLocalSave,"completed cloud run was revived by fallback");
        });
        Test("disk write failure reports failure without claiming a save",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});Directory.CreateDirectory(c.LocalSavePath);
            c.SaveGame(Checkpoint(c));
            Assert(!c.HasLocalSave&&c.Status.Contains("Không ghi được"),"write failure reported success");
        });
        Test("existing Load button chooses server even when local differs",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c,100));Runner.Sync(c);
            c.SaveGame(Checkpoint(c,700));server.Data.score=200;server.Revision++;
            SaveData loaded=null;c.LoadGame(d=>loaded=d);
            Assert(loaded?.score==200&&Disk(c).checkpoint.score==200&&!Disk(c).dirty,"Load did not prefer cloud");
            Assert(server.Data.score==200,"Load uploaded local over the chosen server save");
        });
        Test("empty server falls back to a valid local checkpoint",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SaveGame(Checkpoint(c));SaveData loaded=null;c.LoadGame(d=>loaded=d);
            Assert(loaded?.score==100&&Disk(c).dirty,"empty cloud discarded local save");
        });
        Test("personal best remains after result upload and application restart",()=>
        {
            var c=Reset();c.BeginNewRun(_=>{});c.SubmitResult(7,456);Runner.Sync(c);c=Reset(false);
            var own=c.GetPersonalLeaderboard().attempts;
            Assert(c.PendingScoreCount==0&&own.Length==1&&own[0].score==456&&own[0].level==7,"acknowledgement erased personal score");
        });
        Test("fresh offline profile shows only its own zero score",()=>
        {
            Reset();server.Offline=true;var network=new NetworkManager();LeaderboardResponse shown=null;
            network.LeaderboardLoaded+=r=>shown=r;network.LoadLeaderboard();
            Assert(shown?.attempts.Length==1&&shown.attempts[0].playerId==10&&shown.attempts[0].score==0,"fresh profile exposed cached players");
        });
        Test("online leaderboard accepts more than 100 database results",()=>
        {
            Reset();server.Leaderboard=new LeaderboardResponse{attempts=Enumerable.Range(1,125).Select(i=>new LeaderboardEntry{playerId=20,rank=i,name="Player "+i,level=1,score=1000-i}).ToArray()};
            var network=new NetworkManager();LeaderboardResponse shown=null;network.LeaderboardLoaded+=r=>shown=r;network.LoadLeaderboard();
            Assert(shown?.attempts.Length==125&&!network.IsLocalOnly,"online results were capped");
        });
        Test("opened leaderboard switches back online without a new button",()=>
        {
            Reset();server.Offline=true;var network=new NetworkManager();LeaderboardResponse shown=null;network.LeaderboardLoaded+=r=>shown=r;network.LoadLeaderboard();
            server.Offline=false;Time.unscaledTime=11;
            typeof(NetworkManager).GetMethod("Update",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance).Invoke(network,null);
            Assert(shown?.attempts.Length==2&&!network.IsLocalOnly,"reconnection did not refresh table");
        });
        Test("offline leaderboard includes score from the active gameplay scene",()=>
        {
            Reset();server.Offline=true;TestScene.Objects[typeof(GameScore)]=new GameScore{Score=888};TestScene.Objects[typeof(GameXP)]=new GameXP{CurrentLevel=8};
            var network=new NetworkManager();LeaderboardResponse shown=null;network.LeaderboardLoaded+=r=>shown=r;network.LoadLeaderboard();
            Assert(shown?.attempts.Length==1&&shown.attempts[0].score==888&&shown.attempts[0].level==8,"active personal score missing");
        });
        Console.WriteLine($"{passed} behavioral checks passed.");
    }
}
class FakeServer
{
    public bool Offline,LoseNextAck;
    public long Revision;
    public string Operation,LastBody;
    public SaveData Data;
    public int Requests;
    public Action OnPut;
    public Dictionary<string,ScoreRequest> Results=new();
    public LeaderboardResponse Leaderboard=new(){attempts=new[]{
        new LeaderboardEntry{playerId=20,rank=1,name="Other Player",level=5,score=999},
        new LeaderboardEntry{playerId=10,rank=2,name="Current Player",level=3,score=123}}};
    public (int,string) Handle(UnityWebRequest req)
    {
        Requests++;
        if(Offline)return(0,"");
        if(req.url.EndsWith("/leaderboard"))return(200,JsonUtility.ToJson(Leaderboard));
        if(req.method=="GET")return(200,JsonUtility.ToJson(new CloudSaveResponse{schemaVersion=1,revision=Revision,saveData=Data,operationId=Operation,isCompleted=Data!=null&&Results.ContainsKey(Data.runId)}));
        if(req.method=="PUT")
        {
            LastBody=req.Body;var request=JsonUtility.FromJson<CloudSaveRequest>(req.Body);
            var hook=OnPut;OnPut=null;hook?.Invoke();
            if(Operation!=request.operationId)
            {
                if(request.expectedRevision!=Revision)return(409,"{}");
                Revision++;Operation=request.operationId;Data=request.saveData;
            }
            if(LoseNextAck){LoseNextAck=false;return(0,"");}
            return(200,JsonUtility.ToJson(new SaveAcknowledgement{operationId=Operation,revision=Revision}));
        }
        var score=JsonUtility.FromJson<ScoreRequest>(req.Body);Results[score.runId]=score;return(201,"{}");
    }
}
