using GenericWeb.DeploymentManager.Services;

internal static class UrlReservationInventoryTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _timestamp;
        public void Advance(long milliseconds) => _timestamp += milliseconds;
    }

    internal static async Task<int> RunAsync()
    {
        int passed=0;
        void Check(bool condition,string name)
        {
            if(!condition)throw new InvalidOperationException(name);
            Console.WriteLine("PASS "+name);passed++;
        }
        async Task Reject<T>(Func<Task> run,string name) where T:Exception
        {
            try{await run();}
            catch(T){Check(true,name);return;}
            throw new InvalidOperationException(name);
        }
        var clock=new ManualClock();
        var cache=new UrlReservationInventory(clock);
        int calls=0;
        Task<CommandResult> Read(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new CommandResult(0,"reservation inventory "+(++calls),""));
        }
        var first=await cache.ReadAsync(Read,true,default);
        var warm=await cache.ReadAsync(Read,true,default);
        Check(calls==1&&!first.Reused&&warm.Reused&&first.Output==warm.Output,"URLACL preliminary check reuses only complete inventory");
        var fresh=await cache.ReadAsync(Read,false,default);
        Check(calls==2&&!fresh.Reused&&fresh.Output!=first.Output,"URLACL mutation boundary forces a new inventory");
        clock.Advance(14999);
        Check((await cache.ReadAsync(Read,true,default)).Reused&&calls==2,"URLACL recent preliminary evidence can be reused");
        clock.Advance(1);
        Check(!(await cache.ReadAsync(Read,true,default)).Reused&&calls==3,"URLACL expires at 15 seconds");
        foreach(var result in new CommandResult[]{new(5,"partial",""),new(0,"partial","error"),
            new(0,"[... earlier process output omitted",""),new(0," ","")})
        {
            await Reject<IOException>(()=>cache.ReadAsync(_=>Task.FromResult(result),false,default),"URLACL failed or incomplete inventory rejected");
            var before=calls;
            Check(!(await cache.ReadAsync(Read,true,default)).Reused&&calls==before+1,"URLACL failed fresh check invalidates previous cache");
        }
        await Reject<TimeoutException>(()=>cache.ReadAsync(_=>Task.FromException<CommandResult>(new TimeoutException("fixture")),false,default),
            "URLACL timeout propagates");
        Check(!(await cache.ReadAsync(Read,true,default)).Reused,"URLACL timeout does not preserve old successful evidence");
        using(var cts=new CancellationTokenSource())
        {
            await Reject<OperationCanceledException>(()=>cache.ReadAsync(_=>{cts.Cancel();return Read(default);},false,cts.Token),
                "URLACL cancelled read does not publish evidence");
            Check(!(await cache.ReadAsync(Read,true,default)).Reused,"URLACL cancelled result is not reused");
        }
        var slow=new UrlReservationInventory(clock);
        await slow.ReadAsync(_=>{clock.Advance(16000);return Read(default);},false,default);
        Check(!(await slow.ReadAsync(Read,true,default)).Reused,"URLACL freshness measured from read start, not slow completion");
        var concurrent=new UrlReservationInventory(clock);
        int reads=0;
        var response=new TaskCompletionSource<CommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CommandResult> Delayed(CancellationToken _){reads++;return response.Task;}
        var a=concurrent.ReadAsync(Delayed,true,default);
        var b=concurrent.ReadAsync(Delayed,true,default);
        response.SetResult(new(0,"complete inventory",""));
        var both=await Task.WhenAll(a,b);
        Check(reads==1&&both.Count(x=>x.Reused)==1,"concurrent preliminary URLACL checks share a single successful read");
        await concurrent.ReadAsync(Delayed,false,default);
        Check(reads==2,"fresh URLACL request is not satisfied by a completed preliminary read");
        return passed;
    }
}
