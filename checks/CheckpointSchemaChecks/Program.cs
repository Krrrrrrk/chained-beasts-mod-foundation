using System.Text.Json.Nodes;
using ChainedBeasts.ModFoundation.State;
var checks=0;
void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
void Reject(Action run,string message){try{run();}catch(Exception){checks++;return;}throw new Exception("Accepted: "+message);}
JsonObject Clone(JsonObject x)=>JsonNode.Parse(x.ToJsonString()).AsObject();
JsonObject Current()=>JsonNode.Parse("""
{"runSeed":123,"runStartTime":999,"playerCount":1,"previousArena":null,
"purchaseCount":1,"purchases":[2499],"previousMissionCount":0,"previousMissions":[],
"metaUnlockCount":1,"metaUnlocks":[3],"blockedInjuryCount":1,"blockedInjuries":[601],
"alternateActs":0,"runCursedTier":0,
"playerDatas":[{"playerID":0,"playerName":"Fixture","hp":60,"sessionSkillCount":1,
"sessionInjuryCount":0,"skills":{"None":{"level":-20301,"order":7},"Beast_Lion_Lv1":{"level":1,"order":1}},
"injuries":{},"awardStats":[1,2,3],"previousSurgeryCount":0,"previousSurgeries":[],
"equippedTattoos":[0,0,0],"singleReviveTattooUsed":false,"firstTrainingBonusTattooGiven":false,
"trainerRerollTattooChargesUsed":0}]}
""").AsObject();
JsonObject Legacy(){var x=Current();var p=x["playerDatas"][0];p.AsObject().Remove("skills");p.AsObject().Remove("injuries");p["skillCount"]=2;p["skillLevels"]=new JsonArray(-20301,1);p["skillOrder"]=new JsonArray(7,1);p["injuryCount"]=1;p["injuryLevels"]=new JsonArray(0);p["injuryOrder"]=new JsonArray(0);return x;}
var oldId=CheckpointJson.Identify(Legacy().ToJsonString(),"Solo",0);
Check(oldId.Token==7,"legacy array checkpoint still works");
// Before the fix, the next line reproduces the logged KeyNotFoundException.
var original=Current();var json=original.ToJsonString();var id=CheckpointJson.Identify(json,"Solo",143);
Check(id.Token==7&&id.RunKey==oldId.RunKey&&id.PlayerIds.SequenceEqual(new[]{0}),"current named checkpoint identifies its exact discriminator");
var empty=Clone(original);empty["playerDatas"][0]["skills"].AsObject().Remove("None");
Check(CheckpointJson.Identify(empty.ToJsonString(),"Solo",143).Token==0,"sparse dictionary without None is an unmarked checkpoint");
var invalid=Clone(original);invalid["playerDatas"][0]["skills"]["None"]["level"]=-20302;
Reject(()=>CheckpointJson.Identify(invalid.ToJsonString(),"Solo",143),"unknown named marker");
invalid=Clone(original);invalid["playerDatas"][0]["skills"]["None"]["order"]=0;
Reject(()=>CheckpointJson.Identify(invalid.ToJsonString(),"Solo",143),"marked checkpoint with invalid token");
foreach(var node in new JsonNode[]{null,new JsonArray(),JsonValue.Create(1)}){
 invalid=Clone(original);invalid["playerDatas"][0]["skills"]=node;
 Reject(()=>CheckpointJson.Identify(invalid.ToJsonString(),"Solo",143),"malformed skills dictionary");
}
invalid=Legacy();invalid["playerDatas"][0]["skills"]=Clone(original)["playerDatas"][0]["skills"].DeepCloneCompat();
invalid["playerDatas"][0]["skills"]["None"]["order"]=8;
Reject(()=>CheckpointJson.Identify(invalid.ToJsonString(),"Solo",0),"conflicting legacy/named discriminator");
var wire=Clone(original);wire["playerDatas"][0]["playerName"]=null;wire["previousArena"]="";
var fp=CheckpointWireProjection.Fingerprint(json,3);
Check(fp==CheckpointWireProjection.Fingerprint(wire.ToJsonString(),3),"named checkpoint tolerates only native display normalization");
var padded=Clone(original);padded["metaUnlocks"].AsArray().Add(999);padded["blockedInjuries"].AsArray().Add(888);
Check(fp==CheckpointWireProjection.Fingerprint(padded.ToJsonString(),3),"new count-controlled metadata array capacity is normalized");
foreach(var field in new[]{"metaUnlocks","blockedInjuries"}){
 var changed=Clone(wire);changed[field][0]=999;
 Check(fp!=CheckpointWireProjection.Fingerprint(changed.ToJsonString(),3),"active "+field+" remains part of identity");
}
foreach(var field in new[]{"level","order"}){
 var changed=Clone(wire);changed["playerDatas"][0]["skills"]["Beast_Lion_Lv1"][field]=4;
 Check(fp!=CheckpointWireProjection.Fingerprint(changed.ToJsonString(),3),"named skill "+field+" remains part of identity");
}
var tattoo=Clone(wire);tattoo["playerDatas"][0]["equippedTattoos"][0]=1;
Check(fp!=CheckpointWireProjection.Fingerprint(tattoo.ToJsonString(),3),"new tattoo state is retained");
var extra=Clone(wire);extra["futureField"]=1;
Check(fp!=CheckpointWireProjection.Fingerprint(extra.ToJsonString(),3),"unknown new fields are retained");
invalid=Clone(wire);invalid["metaUnlockCount"]=2;
Reject(()=>CheckpointWireProjection.Fingerprint(invalid.ToJsonString(),3),"truncated metadata array");
var envelope=new CheckpointEnvelope{Identity=id,Players=new(){[0]=new()}};envelope.Players[0].SetFeature("test:spent",true);
var temp=Path.Combine(Path.GetTempPath(),"ChainedBeasts-SchemaChecks-"+Guid.NewGuid().ToString("N"));
try{
 var store=new CheckpointStore(temp);store.Prepare(envelope);store.Commit(id,true);
 var save=new JsonObject{["CheckpointSolo"]=new JsonObject{["runData"]=Clone(original)}}.ToJsonString();
 Check(CheckpointJson.FromSave(save,143).Single().NativeFingerprint==id.NativeFingerprint,"disk save uses current named checkpoint identity");
 Check(store.ReadLocalRestore(wire.ToJsonString(),"Solo",143,3,save).Players[0].GetFeature<bool>("test:spent"),"local resume retains exact feature generation");
 var changed=Clone(wire);changed["playerDatas"][0]["hp"]=1;
 Reject(()=>store.ReadLocalRestore(changed.ToJsonString(),"Solo",143,3,save),"different saved HP cannot restore feature state");
}finally{if(Directory.Exists(temp))Directory.Delete(temp,true);}
Console.WriteLine($"{checks} checkpoint schema regression checks passed; no game initialized and no real save edited.");
static class FixtureClone{public static JsonNode DeepCloneCompat(this JsonNode node)=>JsonNode.Parse(node.ToJsonString());}
