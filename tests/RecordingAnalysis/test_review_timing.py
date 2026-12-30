import os, shutil, subprocess, tempfile, unittest
from pathlib import Path

PROBE = r'''
using NeatWin.Core;
using System.Diagnostics;
var area = new RectI(0,0,1920,1080);
var analyzer = new VisibilityAnalyzer();
foreach (int count in new[]{1,2,4,8})
{
    var desktop = Enumerable.Range(1,count).Select(i => {
        RectI frame = i switch {
           1 => new(370,70,1060,900),
           2 => new(750,20,1160,820),
           3 => new(10,170,910,720),
           4 => new(530,430,920,620),
           _ => new(-25+(i-5)*530,720+(i%2)*80,365,275)
        };
        return new WindowSnapshot(i,frame,frame,area,1,default,true,i==1,true,i-1,96,(uint)i);
    }).ToArray();
    var attention = desktop.ToDictionary(w=>w.Handle,w=>w.Handle<=4?new LayoutAttention(1,.75,1,.7,w.IsForeground):new LayoutAttention(.1,.02,0,0,false));
    var initial = new TaskLayoutContext(Displays:[new(1,area,area)], Focus:new(1,count==1?0:2,4),Attention:attention)
        { IsWorkspaceObservation = true, UseWorkingPairs = true, WorkspaceCause = WorkspaceChangeCause.Focus, ShadowTime = DateTimeOffset.UtcNow };
#if NEW
    initial = initial with { Profile = new(AdaptiveEdges:true) };
    if(args[0]=="memory") initial = initial with { ReturnAnchors = desktop.Skip(1).ToDictionary(w => w.Handle,w=>new ReturnAnchor(w.VisualRect,null,0)) };
#endif
    var options = new TidyOptions();
    int Solve()
    {
        var set=analyzer.SelectVisibleWorkingSet(desktop,includeStackAccess:true);
        var ctx = initial;
#if NEW
        ctx = ctx with { LearningMembers = WorkspacePriority.Participants(set,ctx) };
#endif
        return LayoutDispatch.Create(LayoutRoute.Smart,set,options,null,desktop,ctx).Moves.Count;
    }
    for (int i=0;i<12;i++) Solve();
    int n=96;
    double[] ns=new double[n];long bytes=0;
    int moves=0;
    for(int i=0;i<n;i++){
        long before = GC.GetAllocatedBytesForCurrentThread();
        var start=Stopwatch.GetTimestamp();
        moves+=Solve();
        ns[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        bytes+=GC.GetAllocatedBytesForCurrentThread()-before;
    }
    Array.Sort(ns);
    Console.WriteLine($"WMBENCH {args[0]} n={count} median={ns[48]:f1}us p95={ns[91]:f1}us alloc={bytes/n} moves={moves/n}");
}
'''

class Perf(unittest.TestCase):
    def test_perf(self):
        root=Path(__file__).resolve().parents[2]
        if not (root/'.previous-layout/tests/LayoutModel/LayoutModel.csproj').is_file(): return
        with tempfile.TemporaryDirectory() as tmp:
            builds={}
            for key,src in [('base',root/'.previous-layout'), ('pr',root)]:
                dest=Path(tmp)/key
                shutil.copytree(src/'src/NeatWin.Layout/Core',dest/'src/NeatWin.Layout/Core')
                shutil.copytree(src/'src/NeatWin.Layout/Reference',dest/'src/NeatWin.Layout/Reference')
                model=dest/'tests/LayoutModel'
                model.mkdir(parents=True)
                shutil.copy(src/'tests/LayoutModel/LayoutModel.csproj',model)
                (model/'Program.cs').write_text(('#define NEW\n' if key=='pr' else '')+PROBE,encoding='utf8')
                subprocess.run(['dotnet','build','-c','Release'],cwd=model,check=True)
                builds[key]=str(model/'bin/Release/net10.0/LayoutModel.dll')
            for name in ['base','pr','memory','pr','base']:
                subprocess.run(['dotnet',builds['base' if name=='base' else 'pr'],name],check=True,env=dict(os.environ,DOTNET_TieredCompilation='0'))

