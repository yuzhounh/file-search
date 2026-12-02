using System.IO;
using System.Text.RegularExpressions;
using FileSearch.Core;

internal static class SearchScaleSmoke
{
    public static int Run()
    {
        try
        {
            var project=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../"));
            var run=Path.Combine(project,"tmp","Search Scale",Guid.NewGuid().ToString("N"));
            var store=new IndexStore(Path.Combine(run,"content.db"),bodyOnly:true);
            var drive=Path.GetPathRoot(project)!;
            store.RegisterVolumes([new(drive,"fixture-volume","Fixture",true,true)]);
            var allowed=Path.Combine(drive,"Allowed");
            var rules=new List<NameIndexRule>{NameIndexRule.Create(false,drive,"",false)};
            for(var i=0;i<200;i++)rules.Add(NameIndexRule.Create(i%2==0,Path.Combine(allowed,"Child "+i),"",false));
            rules.Add(NameIndexRule.Create(true,allowed,"",false));
            store.NameIndexPolicy=new(rules,true);
            var expected=Path.Combine(allowed,"report.txt");var blocked=Path.Combine(drive,"Blocked","excluded.txt");
            var client=new FixtureClient([new(blocked,"excluded.txt",1,1),new(expected,"report.txt",1,1)]);
            var result=new EverythingSearch(store,client).SearchAsync("",false,null,null,SearchSort.Name,false,default).GetAwaiter().GetResult();
            if(result.Files.Count!=1||result.Files[0].Path!=expected)throw new Exception("Ordered local filtering changed result membership");
            if(client.Query.Length>4096)throw new Exception("Large policy generated an unbounded native query");
            var pattern=Regex.Match(client.Query,"path:regex:\"([^\"]+)\"").Groups[1].Value;
            if(!Regex.IsMatch(expected,pattern,RegexOptions.IgnoreCase))throw new Exception("Drive-root query fails for a normal descendant");
            Console.WriteLine("PASS: large policy stays compact, preserves ordered membership, and matches drive-root descendants; chars="+client.Query.Length);
            var accepted = Enumerable.Range(0, 731).Select(i => new FileEntry(Path.Combine(allowed, $"kept-{i:D4}.txt"), $"kept-{i:D4}.txt", 1, 1)).ToArray();
            var rejected = Enumerable.Range(0, 1600).Select(i => new FileEntry(Path.Combine(drive, "Blocked", $"drop-{i}.txt"), $"drop-{i}.txt", 1, 1));
            var sparseClient = new FixtureClient(rejected.Concat(accepted).ToArray());
            var search = new EverythingSearch(store, sparseClient);
            var first = search.SearchAsync("", false, null, null, SearchSort.Name, false, default).GetAwaiter().GetResult();
            var last = search.SearchAsync("", false, null, first.Next, SearchSort.Name, false, default).GetAwaiter().GetResult();
            if (!sparseClient.Limits.Take(2).SequenceEqual(new uint[] {1024, 4096}) || first.Files.Count != 500 || last.Total != accepted.Length ||
                !first.Files.Concat(last.Files).Select(f => f.Path).SequenceEqual(accepted.Select(f => f.Path)))
                throw new InvalidOperationException("Adaptive candidate batches changed filtered pagination");
            Console.WriteLine("PASS: sparse filtering expands the batch and returns both pages in order without duplicates");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
    private sealed class FixtureClient(FileEntry[] entries):IEverythingClient
    {
        public string Query="";
        public List<uint> Limits { get; } = [];
        public Task<EverythingBatch> QueryAsync(string query,uint offset,uint limit,uint sort,CancellationToken token)
        {
            Query=query; Limits.Add(limit);
            return Task.FromResult(new EverythingBatch(entries.Skip((int)offset).Take((int)limit).ToArray(),(uint)entries.Length,sort));
        }
    }
}
