using System.Numerics;
using Radar;
using GameHelper.Navigation;
using SekhemaHelper;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
foreach (var (w,h) in new[] {(5000,1000),(2000,9800),(6000,6000),(1,100000),(130000,1),(1024,512)})
foreach (var bytes in new[] {4, 529003, 32 << 20, 64 << 20})
{
    var raster = MapRaster.Fit(w,h,4096,8192,bytes);
    Check(raster.Width is > 0 and <= 4096 && raster.Height is > 0 and <= 8192 &&
        raster.Width*raster.Height*4 <= Math.Min(bytes,32 << 20), "Raster budget");
    Check(raster.Offset(w-1,h-1,w,h) == raster.Width*raster.Height-1, "Projected edge");
    Check(raster.Offset(w/2,h/2,w,h) == raster.Height/2*raster.Width+raster.Width/2, "Projected center");
}
Check(MapRaster.Fit(512,512,4096,8192,0)==default, "Exhausted aggregate budget");
var grid = Enumerable.Repeat((byte)0x11, 32 * 64).ToArray();
var doors = new HashSet<(int,int)> {(-1,0),(64,0),(10,10)};
foreach (var (x,y) in new[] {(-1,0),(64,0),(0,-1),(0,64),(int.MaxValue,1)})
    Check(!LineWalker.IsWalkable(grid,32,x,y,doors), "Raster bounds");
Check(!LineWalker.IsWalkable(grid,0,0,0), "Zero stride");
var random = new Random(42);
for (int i=0;i<grid.Length;i++) grid[i]=(byte)random.Next(256);
for (int i=0;i<20000;i++) {
    var a=new Vector2(random.Next(64),random.Next(64)); var b=new Vector2(random.Next(64),random.Next(64));
    var counted=LineWalker.CheckLine(grid,32,a,b,doors);
    Check(counted.IsClear==LineWalker.IsLineClear(grid,32,a,b,doors), "Line visibility changed");
    Check(counted.TotalCells==(int)Math.Max(Math.Abs(a.X-b.X),Math.Abs(a.Y-b.Y))+1, "Line count");
}
Array.Fill(grid,(byte)0x11);
for(int y=0;y<64;y++) grid[y*32+16]=0;
Check(WalkablePathfinder.FindPath(grid,32,new(4,4),new(50,4))==null,"Disconnected wall");
doors=new();for(int x=32;x<34;x++)doors.Add((x,30));
var route=WalkablePathfinder.FindPath(grid,32,new(4,4),new(50,4),doors);
Check(route is {Count:>1},"Door bridge");
for(int i=1;i<route!.Count;i++) Check(LineWalker.IsLineClear(grid,32,route[i-1],route[i],doors),"Invalid path segment");
using var cancelled = new CancellationTokenSource();cancelled.Cancel();
try {WalkablePathfinder.FindPath(grid,32,new(4,4),new(50,4),cancellationToken:cancelled.Token);throw new Exception("Missing cancellation");}catch(OperationCanceledException){}
try {WalkablePathfinder.SmoothPath(grid,32,route,cancellationToken:cancelled.Token);throw new Exception("Missing smoothing cancellation");}catch(OperationCanceledException){}
var missing = new CrystalTerrain([],0,null,true);
var closed = new CrystalTerrain(grid,32,null,true);
var open = new CrystalTerrain(grid,32,doors,true);
Check(!missing.Matches(grid,32,null,true) && !closed.Matches(grid,32,doors,true) &&
    open.Matches(grid,32,new(doors),true) && !open.Matches(grid,16,doors,true), "Stationary route invalidation");
Vector2 src = new(4,4), dst = new(50,4);
var blocked = new CrystalLegs(closed,null,default);
Check(blocked.Oriented(src,dst).Reason == "Disconnected","Blocked leg fallback");
var connected = new CrystalLegs(open,blocked,default);
Check(connected.Oriented(src,dst).Reason=="A*","Door change must invalidate cached leg");
connected.Complete();
var repeated = new CrystalLegs(open,connected,default);
var reverse = repeated.Oriented(dst,src);
Check(repeated.Reused==1 && reverse.Path[0]==dst && reverse.Path[^1]==src,"Cached leg must follow new orientation");

SekhemaFloor Floor()
{
    var floor = new SekhemaFloor();
    floor.Layers.Add([new(){Layer=0,Index=0,Reward="Merchant"},new(){Layer=0,Index=1}]);
    floor.Layers.Add([new(){Layer=1,Index=0}]);
    foreach (var room in floor.Layers[0]) room.NextConnections.Add(0);
    return floor;
}
var original = Floor();
var projected = Floor();
projected.Layers[0][0].ScreenPos = Vector2.One;
Check(original.SameGraph(projected),"Widget projection invalidated graph");
projected.Layers[0][0].NextConnections.Clear();
Check(!original.SameGraph(projected),"Connection change ignored");
var settings = new SekhemaHelperSettings { DrawBestPath=true, SuppressMerchantLowWater=true, MerchantWaterThreshold=100 };
settings.Profiles[settings.CurrentProfile].RewardWeights["Merchant"]=50;
var calc = new WeightCalculator(settings) { Water=0 };
var plan = new RoomPlan();
plan.Update(original,settings,calc);
Check(plan.Path[0].room==1,"Low water must suppress merchant");
calc.Water=200;
plan.Update(original,settings,calc);
Check(plan.Path[0].room==0,"Water change must restore merchant");
var scores = new Dictionary<(int,int),double> { [(0,0)]=2, [(0,1)]=10, [(1,0)]=5 };
PathFinder.FindBestPath(original,scores,out var ranking);
Check(ranking.Total==15 && ranking.Alternative==7,"Routes merging at boss lost alternative score");
Console.WriteLine("PASS: terrain, door changes, leg reuse, room graph, water suppression, alternative ranking");

var cache=new PathWorkCache<int>();
async Task PumpUntil(Func<bool> condition) {
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while(!condition()){deadline.Token.ThrowIfCancellationRequested(); await Task.Delay(5);cache.Pump();}
}
int calls=0;
ComputedPath Fail(int key, Vector2 p,List<Vector2>? old,int seg,CancellationToken ct){Interlocked.Increment(ref calls);return new(null,"failed");}
cache.Schedule(new[]{(1,new Vector2(1,1))},Vector2.Zero,0,3,3000,Fail);
await PumpUntil(()=>cache.Paths.ContainsKey(1));
cache.Schedule(new[]{(1,new Vector2(1,1))},Vector2.Zero,0,3,3000,Fail);
Check(!cache.IsBusy && calls==1,"Negative cache retry");
cache.Schedule(new[]{(1,new Vector2(1,1))},Vector2.Zero,1,3,3000,Fail);
await PumpUntil(()=>calls==2);await Task.Delay(20);cache.Pump();
var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
cache.Reset();
cache.Schedule(new[]{(2,new Vector2(2,2))},Vector2.Zero,0,3,3000,(_,p,old,seg,ct)=>{started.SetResult();ct.WaitHandle.WaitOne();ct.ThrowIfCancellationRequested();return default;});
await started.Task.WaitAsync(TimeSpan.FromSeconds(5));cache.Reset();
cache.Schedule(new[]{(3,new Vector2(3,3))},Vector2.Zero,0,3,3000,(_,p,old,seg,ct)=>new([p],"found"));
await PumpUntil(()=>cache.Paths.ContainsKey(3));Check(!cache.Paths.ContainsKey(2),"Stale area result published");
cache.Schedule(new[]{(3,new Vector2(3,3))},Vector2.Zero,0,3,3000,Fail);
Check(!cache.IsBusy && calls==2,"Fresh path launched work");
cache.Schedule(Array.Empty<(int,Vector2)>(),Vector2.Zero,0,3,3000,Fail);
Check(cache.Paths.Count==0,"Removed target still visible");
cache.Reset();
var targets=Enumerable.Range(0,13).Select(i=>(i,new Vector2(i,i))).ToArray();
for(int i=0;i<20 && cache.Paths.Count<13;i++){
 cache.Schedule(targets,Vector2.Zero,0,3,3000,(_,p,old,seg,ct)=>new([p],"found"));await Task.Delay(15);cache.Pump();
}
Check(cache.Paths.Count==13,"Far targets starved");cache.Reset();
Console.WriteLine("PASS: bounds, 20000 lines, disconnected paths, doors, cancellation, retry invalidation, area isolation, fair batches");

var entities=new System.Collections.Concurrent.ConcurrentDictionary<int,object>();
for(int i=0;i<10000;i++)entities[i]=new object();
long Walk(bool snapshot){long n=0;if(snapshot){foreach(var v in entities.Values)n++;}else{foreach(var kv in entities)n++;}return n;}
Walk(true);Walk(false);
long Alloc(bool snapshot){long start=GC.GetAllocatedBytesForCurrentThread();for(int i=0;i<100;i++)Walk(snapshot);return GC.GetAllocatedBytesForCurrentThread()-start;}
Console.WriteLine($"100 scans of 10000 entities: Values allocated {Alloc(true)} bytes; direct enumeration {Alloc(false)} bytes");
