using AutoRetainer.Modules.Voyage.VoyageCalculator;
using AutoRetainerAPI.Configuration;
using Lumina.Excel.Sheets;

namespace AutoRetainer.Modules.Voyage.Tasks;

internal static unsafe class TaskCalculateAndPickBestExpRoute
{
    private static volatile bool Calculating = false;
    /// <summary>上一次計算沒有排出航線（擲出或算不出來）；等待那一步看到就回 null 中止佇列，不等滿 60 分鐘。</summary>
    private static volatile bool Failed = false;
    internal static volatile bool Stop = false;
    internal static void Enqueue(SubmarineUnlockPlan unlock = null)
    {
        Stop = false;
        VoyageUtils.Log($"Task enqueued: {nameof(TaskCalculateAndPickBestExpRoute)} (plan: {unlock})");
        P.TaskManager.Enqueue(() => Calculate(unlock));
        P.TaskManager.Enqueue(WaitUntilCalculationStopped, new(timeLimitMS: 60 * 60 * 1000));
    }

    internal static void Calculate(SubmarineUnlockPlan unlock)
    {
        Failed = false;
        if(Stop)
        {
            Stop = false;
            return;
        }
        var calc = new Calculator();
        var curSubMaps = CurrentSubmarine.GetMaps();
        var curSub = CurrentSubmarine.Get();
        if(curSub == null) throw new InvalidOperationException(CurrentSubmarine.Unavailable);
        Calculating = true;
        var curSubRank = curSub->RankId;
        var prioList = unlock?.GetPrioritizedPointList();
        void Run()
        {
            VoyageMain.WaitOverlay.IsProcessing = true;
            var scheduled = false;
            try
            {
                double exp = 0;
                uint[] path = null;
                var selectedMap = 0;
                if(prioList != null) VoyageUtils.Log($"Prioritized point list: {prioList.Select(x => $"{VoyageUtils.GetSubmarineExplorationName(x.point)} ({x.justification})").Print()}");
                var calcCnt = 0;
                void Calc()
                {
                    if(calcCnt > 1) throw new Exception("Could not calculate best path.");
                    calcCnt++;
                    foreach(var map in curSubMaps)
                    {
                        calc.RouteBuild.Value.ChangeMap((int)map);
                        var doCalc = false;
                        if(prioList != null && prioList.Count > 0)
                        {
                            var point = VoyageUtils.GetSubmarineExploration(prioList[0].point);
                            if(point == null || point?.Map.RowId != map || point?.RankReq > curSubRank)
                            {
                                //
                            }
                            else
                            {
                                doCalc = true;
                                VoyageUtils.Log($"Adding point: {VoyageUtils.GetSubmarineExplorationName(prioList[0].point)} ({prioList[0].justification})");
                                calc.MustInclude.Add(VoyageUtils.GetSubmarineExploration(prioList[0].point).Value);
                            }
                        }
                        else
                        {
                            doCalc = true;
                        }
                        if(doCalc)
                        {
                            var best = calc.FindBestPath(map);
                            if(best != null && best.Value.path != null)
                            {
                                var xptime = best.Value.exp / (double)best.Value.duration.TotalHours;
                                VoyageUtils.Log($"Path {best.Value.path.Select(z => $"{z}/{Svc.Data.GetExcelSheet<SubmarineExploration>().GetRowOrDefault(z)?.Location}").Print()}, is best for map {map} with {best.Value.duration} duration and {best.Value.exp} exp ({xptime} exp/hour)");
                                if(xptime > exp)
                                {
                                    selectedMap = (int)map;
                                    exp = xptime;
                                    path = best.Value.path;
                                }
                            }
                        }
                        else
                        {
                            VoyageUtils.Log($"Map {map} skipped because it has no zones to unlock");
                        }
                    }
                }
                Calc();
                if(path == null)
                {
                    VoyageUtils.Log($"Path was null. Retrying without plan...");
                    calc.MustInclude.Clear();
                    prioList = null;
                    Calc();
                }
                if(path == null) throw new Exception("Could not calculate a route even without the unlock plan.");
                VoyageUtils.Log($"Path {path.Select(z => $"{z}/{Svc.Data.GetExcelSheet<SubmarineExploration>().GetRowOrDefault(z)?.Location}").Print()}, is determined best on map {selectedMap} with ({exp} exp/hour)");
                new TickScheduler(delegate
                {
                    TaskPickSubmarineRoute.EnqueueImmediate((uint)selectedMap, path);
                    Calculating = false;
                });
                scheduled = true;
            }
            catch(Exception e)
            {
                DuoLog.Error($"Critical error occurred during path optimization: {e.Message}");
                e.Log();
            }
            finally
            {
                // 排出航線的那條路徑在框架執行緒上、排完選航線才歸零；其餘每條路徑都在這裡歸零並標記失敗。
                if(!scheduled)
                {
                    Failed = true;
                    Calculating = false;
                }
                VoyageMain.WaitOverlay.IsProcessing = false;
            }
        }
        if(C.VoyageDisableCalcMultithreading)
        {
            Run();
        }
        else
        {
            Task.Run(Run);
        }
    }

    internal static bool? WaitUntilCalculationStopped()
    {
        if(Calculating) return false;
        if(!Failed) return true;
        PluginLog.Information("[Voyage] Route calculation failed; aborting the queue instead of waiting for the 60-minute limit.");
        return null;
    }
}
