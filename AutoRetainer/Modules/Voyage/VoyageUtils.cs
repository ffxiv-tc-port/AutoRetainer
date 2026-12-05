using AutoRetainer.Internal;
using AutoRetainer.Modules.Voyage.Readers;
using AutoRetainer.Modules.Voyage.VoyageCalculator;
using AutoRetainerAPI.Configuration;
using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.ExcelServices.TerritoryEnumeration;
using ECommons.GameHelpers;
using ECommons.Interop;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace AutoRetainer.Modules.Voyage;

/// <summary>
/// <see cref="VoyageUtils.SelectRoutePointSafe(string, out uint)"/> 的結果。
/// ⚠️ 零值刻意是 <see cref="Unknown"/> 而不是 <see cref="Selected"/> ——
/// 讓 default 落在樂觀值上，任何漏填的路徑都會靜默變成「成功」。
/// </summary>
internal enum RoutePointPickResult
{
    Unknown,
    /// <summary>真的按下去了。</summary>
    Selected,
    /// <summary>面板上找得到這個點，但遊戲判定不可選（航行距離不足、未解鎖、等級不足…）。</summary>
    NotSelectable,
    /// <summary>面板上根本沒有這個名字的點位（多半是海圖選錯，或計畫來自別的服務版本）。</summary>
    NotFound,
    /// <summary>航線面板當下不在或還沒 ready。</summary>
    PanelUnavailable,
}

internal static unsafe class VoyageUtils
{
    /// <remarks>
    /// CSFramework.Instance() 是 isPointer:true 的靜態位址，會合法回 null，裸解參考是攔不到的 AVE。
    /// 讀不到就當作「視窗非作用中」＝不啟用暫停指派（不擅自覆寫使用者原本的行為）。
    /// </remarks>
    internal static bool DontReassign
    {
        get
        {
            if(C.TempCollectB == LimitedKeys.None || !IsKeyPressed(C.TempCollectB)) return false;
            var framework = CSFramework.Instance();
            return framework != null && !framework->WindowInactive;
        }
    }

    internal static uint[] Workshops = [Houses.Company_Workshop_Empyreum, Houses.Company_Workshop_The_Goblet, Houses.Company_Workshop_Mist, Houses.Company_Workshop_Shirogane, Houses.Company_Workshop_The_Lavender_Beds];

    internal static bool ShouldEnterWorkshop()
    {
        return ((Data.WorkshopEnabled && Data.AreAnyEnabledVesselsReturnInNext(5 * 60, Data.ShouldWaitForAllWhenLoggedIn())) || (Utils.GetReachableRetainerBell(false) == null)) && Player.IsInHomeWorld;
    }

    internal static SubmarineUnlockPlan GetDefaultSubmarineUnlockPlan(bool New = true)
    {
        var ret = C.SubmarineUnlockPlans.FirstOrDefault(x => x.GUID == C.DefaultSubmarineUnlockPlan);
        if(ret == null && New) return new();
        return ret;
    }

    // 以下四支是部署頁每幀每個角色都會呼叫的狀態圖示判斷，寫成迴圈只是不要每幀配置閉包與列舉器；
    // 判斷內容、呼叫順序與短路點都與等價的 Where／Any 寫法一致。
    internal static bool IsNotEnoughSubmarinesEnabled(this OfflineCharacterData data)
    {
        var subs = data.GetVesselData(VoyageType.Submersible);
        var enabledCount = 0;
        foreach(var x in subs)
        {
            if(data.GetEnabledVesselsData(VoyageType.Submersible).Contains(x.Name)) enabledCount++;
        }
        return subs.Count > enabledCount;
    }

    internal static bool IsThereNotAssignedSubmarine(this OfflineCharacterData data)
    {
        foreach(var x in data.GetVesselData(VoyageType.Submersible))
        {
            if(data.GetEnabledVesselsData(VoyageType.Submersible).Contains(x.Name) && x.ReturnTime == 0) return true;
        }
        return false;
    }

    internal static bool AreAnySuboptimalBuildsFound(this OfflineCharacterData data)
    {
        foreach(var s in data.GetVesselData(VoyageType.Submersible))
        {
            if(!data.GetEnabledVesselsData(VoyageType.Submersible).Contains(s.Name)) continue;
            var adata = data.GetAdditionalVesselData(s.Name, VoyageType.Submersible);
            if(adata.IsUnoptimalBuild(out _))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool AreAnyInvalidRedeploysActive(this OfflineCharacterData data)
    {
        var anyEnforced = false;
        foreach(var x in C.SubmarineUnlockPlans)
        {
            if(x.EnforcePlan)
            {
                anyEnforced = true;
                break;
            }
        }
        if(anyEnforced)
        {
            foreach(var s in data.GetVesselData(VoyageType.Submersible))
            {
                if(!data.GetEnabledVesselsData(VoyageType.Submersible).Contains(s.Name)) continue;
                var adata = data.GetAdditionalVesselData(s.Name, VoyageType.Submersible);
                if(adata.VesselBehavior == VesselBehavior.Redeploy)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool IsUnoptimalBuild(this AdditionalVesselData adata, out string justification)
    {
        // 組裝字串只在有規則落在這個等級範圍時才需要；沒設任何規則時每幀每艘都組一次是白工。
        string conf = null;
        //PluginLog.Information($"{conf}");
        foreach(var x in C.UnoptimalVesselConfigurations)
        {
            if(adata.Level >= x.MinRank && adata.Level <= x.MaxRank)
            {
                conf ??= adata.GetSubmarineBuild().Trim();
                if(x.ConfigurationsInvert)
                {
                    //PluginLog.Information($"{conf} vs {x.Configurations.Print()}={conf.EqualsIgnoreCaseAny(x.Configurations)}");
                    if(!conf.EqualsIgnoreCaseAny(x.Configurations))
                    {
                        justification = $"Build is not {x.Configurations.Print()}";
                        return true;
                    }
                }
                else
                {
                    foreach(var inv in x.Configurations)
                    {
                        if(conf.EqualsIgnoreCase(inv))
                        {
                            justification = $"Build is {conf}";
                            return true;
                        }
                    }
                }
            }
        }
        justification = default;
        return false;
    }

    internal static SubmarineExploration? GetSubmarineExploration(uint id)
    {
        return Svc.Data.GetExcelSheet<SubmarineExploration>().GetRowOrDefault(id);
    }

    internal static string GetSubmarineExplorationName(uint id)
    {
        return GetSubmarineExploration(id)?.ConvertDestination();
    }

    internal static string GetMapName(uint id)
    {
        return Svc.Data.GetExcelSheet<SubmarineMap>().GetRowOrDefault(id)?.Name.ToString();
    }

    internal static int? GetVesselIndex(string name, VoyageType type)
    {
        var housing = HousingManager.Instance();
        if(housing == null) return null;
        var w = housing->WorkshopTerritory;
        if(w == null) return null;
        var adata = GetAdditionalVesselData(Data, name, type);
        if(adata.IndexOverride > 0) return adata.IndexOverride - 1;
        if(type == VoyageType.Airship)
        {
            var v = w->Airship.Data;
            for(var i = 0; i < v.Length; i++)
            {
                var sub = v[i];
                if(GenericHelpers.Read(sub.Name) == name)
                {
                    return i;
                }
            }
        }
        if(type == VoyageType.Submersible)
        {
            var v = w->Submersible.Data;
            for(var i = 0; i < v.Length; i++)
            {
                var sub = v[i];
                if(GenericHelpers.Read(sub.Name) == name)
                {
                    return i;
                }
            }
        }
        return null;
    }

    internal static List<(uint point, string justification)> GetPrioritizedPointList(this SubmarineUnlockPlan plan)
    {
        var ret = new List<(uint point, string justification)>();
        // 契約：讀不到工房潛水艇資料時 IsMapUnlocked／IsMapExplored 全回 false，推出來的清單沒有意義 ⇒ 回空清單。
        if(!P.SubmarineUnlockPlanUI.IsSubDataAvail()) return ret;
        if(plan.UnlockSubs)
        {
            foreach(var x in Unlocks.PointToUnlockPoint.Where(z => z.Value.Point < 9000 && z.Value.Sub))
            {
                if(!P.SubmarineUnlockPlanUI.IsMapExplored(x.Key, true) && P.SubmarineUnlockPlanUI.IsMapUnlocked(x.Key, true))
                {
                    ret.Add((x.Key, $"submarine slot from {VoyageUtils.GetSubmarineExplorationName(x.Key)}"));
                }
            }
            foreach(var unlock in Unlocks.PointToUnlockPoint.Where(x => x.Value.Sub))
            {
                var path = Unlocks.FindUnlockPath(unlock.Key);
                path.Reverse();
                foreach(var x in path)
                {
                    // ≥9000 是「預設已解鎖」哨兵，不是點位；進了清單會被當成錨點去查表。
                    if(x.Item2.Point < 9000 && !ret.Any(z => z.point == x.Item2.Point) && !P.SubmarineUnlockPlanUI.IsMapUnlocked(x.Item1, true))
                    {
                        ret.Add((x.Item2.Point, $"{GetSubmarineExplorationName(x.Item1)} on the path to {GetSubmarineExplorationName(unlock.Key)} not unlocked"));
                    }
                }
            }
        }

        // 兩個開關都開才是「同圖先收乾淨」；UnlockRouteAlsoExploreUnexplored 關著時
        // 根本不會排未探索的點，先後順序也就沒有意義。
        var exploreFirst = C.UnlockRouteExploreBeforeUnlock && C.UnlockRouteAlsoExploreUnexplored;

        // 🔴 未探索段會決定整份清單鎖定哪一張地圖(它排在開新點之前),所以這裡必須先排除
        //    「目前這艘潛水艇等級不夠、跑不到」的點位 —— 否則那種點位會把錨點吃掉,
        //    下游 GetUnlockPointsFromPlan 再依 RankReq 把它濾掉,結果是「別的地圖的新點也一起被擋住」,
        //    要等潛水艇升到那一級才會恢復。判準與下游逐字相同(subLevel >= RankReq)。
        //    讀不到目前這艘(沒開工房面板、只是開著規劃器視窗看清單)就不過濾,清單照樣顯示完整。
        var currentSub = CurrentSubmarine.Get();
        var currentSubRank = currentSub == null ? -1 : (int)currentSub->RankId;

        // 挑點順序由 C.UnlockRouteExploreBeforeUnlock 決定：true（預設）＝先把同一張地圖上「已解鎖但未探索」的點收乾淨，
        // 再去開新點；false＝先開新點，沒有新點可開時才回頭補跑未探索的點。
        // 🔴 兩段各自的 break 都以 ret.First() 所在的地圖為準（一趟航行只跑一張圖），所以「哪一段先跑」同時決定「這一趟鎖定哪張圖」：
        //    先跑未探索段時錨點落在「還有未探索點的最小 id 地圖」，那張圖全部探索完之後錨點自然往後推，不會卡住。
        //    ⚠️ UnlockSubs 那兩段沒有地圖約束，它們若先加了點，錨點就是那些點所在的圖。
        // 錨點或這個點查不到表列就當作不同圖（停止再加），不擲例外。
        bool IsOnAnchorMap(uint key)
        {
            var anchorMap = GetSubmarineExploration(ret[0].point)?.Map.RowId;
            return anchorMap != null && anchorMap == GetSubmarineExploration(key)?.Map.RowId;
        }

        void AddPointsToUnlockNew()
        {
            foreach(var x in Unlocks.PointToUnlockPoint.Where(z => z.Value.Point < 9000 && !plan.ExcludedRoutes.Contains(z.Key)))
            {
                if(ret.Count > 0 && !IsOnAnchorMap(x.Key)) break;
                if(!P.SubmarineUnlockPlanUI.IsMapUnlocked(x.Key, true) && P.SubmarineUnlockPlanUI.IsMapUnlocked(x.Value.Point, true) && !ret.Any(z => z.point == x.Value.Point))
                {
                    ret.Add((x.Value.Point, $"{VoyageUtils.GetSubmarineExplorationName(x.Key)} not unlocked{(exploreFirst ? " (new point, picked after same-map cleanup)" : "")}"));
                }
            }
        }

        // 補跑「已解鎖但未探索」的點（解鎖模式只會跑「探索後能解鎖新點」的點，終端點位被解鎖成
        // 可選之後不會自己被跑過一次，所以永遠不會打勾）。
        // 📌 C.UnlockRouteAlsoExploreUnexplored 的實際預設是 true（Config.cs）
        void AddUnexploredPoints()
        {
            if(!C.UnlockRouteAlsoExploreUnexplored) return;
            foreach(var x in Unlocks.PointToUnlockPoint.Where(z => z.Value.Point < 9000 && !plan.ExcludedRoutes.Contains(z.Key)))
            {
                if(ret.Count > 0 && !IsOnAnchorMap(x.Key)) break;
                if(P.SubmarineUnlockPlanUI.IsMapUnlocked(x.Key, true) && !P.SubmarineUnlockPlanUI.IsMapExplored(x.Key, true) && (currentSubRank < 0 || currentSubRank >= GetSubmarineExploration(x.Key)?.RankReq) && !ret.Any(z => z.point == x.Key))
                {
                    ret.Add((x.Key, $"{VoyageUtils.GetSubmarineExplorationName(x.Key)} unlocked but not explored{(exploreFirst ? " (same-map cleanup, before new points)" : " (last resort, only when nothing left to unlock)")}"));
                }
            }
        }

        if(exploreFirst)
        {
            AddUnexploredPoints();
            AddPointsToUnlockNew();
        }
        else
        {
            AddPointsToUnlockNew();
            AddUnexploredPoints();
        }

        return ret;
    }

    internal static SubmarineUnlockPlan GetSubmarineUnlockPlanByGuid(string guid)
    {
        return C.SubmarineUnlockPlans.FirstOrDefault(x => x.GUID == guid);
    }

    /// <summary>等同 <c>C.SubmarinePointPlans.FirstOrDefault(x =&gt; x.GUID == guid)</c>，但不配置閉包與列舉器（部署頁每幀每艘都會問）。</summary>
    internal static SubmarinePointPlan GetSubmarinePointPlanByGuid(string guid)
    {
        foreach(var x in C.SubmarinePointPlans)
        {
            if(x.GUID == guid) return x;
        }
        return null;
    }

    internal static SubmarineMap? GetMap(this SubmarinePointPlan plan)
    {
        if(plan.Points.Count == 0) return null;
        return GetSubmarineExploration(plan.Points[0])?.Map.Value;
    }

    internal static string GetPointPlanName(this SubmarinePointPlan plan)
    {
        if(plan == null) return "No or unknown plan selected";
        if(plan.Name.Length > 0) return plan.Name;
        if(plan.Points.Count == 0) return $"Plan {plan.GUID}";
        // plan.Points 可以由使用者從剪貼簿貼進來，所以點位 ID 不可信。
        // 查無此列時顯示 "?<id>" 而不是靜默略過:讓「這個計畫有壞點位」在列上直接看得見。
        // 刻意不指定取表語言：語言參數是死參數。
        var sheet = Svc.Data.GetExcelSheet<SubmarineExploration>();
        return $"{plan.GetMap()?.Name}: {plan.Points.Select(x => sheet.TryGetRow(x, out var row) ? row.Location.ToString() : $"?{x}").Join("→")}";
    }

    internal static uint GetMapId(this SubmarinePointPlan plan)
    {
        return GetMap(plan)?.RowId ?? 0;
    }

    internal static PanelType GetCurrentWorkshopPanelType()
    {
        if(TryGetAddonByName<AtkUnitBase>("SelectString", out var addon) && IsAddonReady(addon))
        {
            if(Utils.GetEntries((AddonSelectString*)addon).Any(x => x.EqualsIgnoreCaseAny(Lang.SubmarineManagement)))
            {
                return PanelType.TypeSelector;
            }
            // 🔴 走 Utils.TryGetNodeText(上界、元素、節點型別都驗):GetAsAtkTextNode() 是 [MemberFunction],
            //    對 null 節點呼叫＝當場 AVE,而 &...->NodeText 是靜默的毒指標 0xC0。
            //    讀不到面板標題就回 Unknown ＝「認不出這是哪種面板」,與既有的「三種都比不中」
            //    同一條路徑(fail-closed:呼叫端不會據此把潛艇當飛空艇操作)。
            if(!Utils.TryGetNodeText(&addon->UldManager, 3, out var text)) return PanelType.Unknown;
            if(Lang.IsPanelSubmersible(text))
            {
                return PanelType.Submersible;
            }
            if(Lang.IsPanelAirship(text))
            {
                return PanelType.Airship;
            }
            return PanelType.Unknown;
        }
        return PanelType.None;
    }

    internal static void Log(string text)
    {
        DebugLog($"[Voyage] {text}");
    }

    internal static List<OfflineVesselData> GetVesselData(this OfflineCharacterData data, VoyageType type)
    {
        if(type == VoyageType.Airship) return data.OfflineAirshipData;
        if(type == VoyageType.Submersible) return data.OfflineSubmarineData;
        throw new ArgumentOutOfRangeException(nameof(type));
    }

    internal static HashSet<string> GetEnabledVesselsData(this OfflineCharacterData data, VoyageType type)
    {
        if(type == VoyageType.Airship) return data.EnabledAirships;
        if(type == VoyageType.Submersible) return data.EnabledSubs;
        throw new ArgumentOutOfRangeException(nameof(type));
    }

    /*internal static HashSet<string> GetFinalizeVesselsData(this OfflineCharacterData data, VoyageType type)
    {
        if (type == VoyageType.Airship) return data.FinalizeAirships;
        if (type == VoyageType.Submersible) return data.FinalizeSubs;
        throw new ArgumentOutOfRangeException(nameof(type));
    }*/

    internal static bool IsVoyagePanel(this IGameObject obj)
    {
        return obj != null && Utils.ObjectNameEquals(obj, Lang.PanelName);
    }

    internal static bool IsVoyageCondition()
    {
        return Svc.Condition[ConditionFlag.OccupiedInEvent] || Svc.Condition[ConditionFlag.OccupiedInQuestEvent];
    }

    internal static bool IsInVoyagePanel()
    {
        if(IsVoyageCondition() && Svc.Targets.Target.IsVoyagePanel())
        {
            return true;
        }
        return false;
    }

    internal static bool TryGetNearestVoyagePanel(out IGameObject obj)
    {
        //Data ID: 2007820
        if(Svc.Objects.TryGetFirst(x => Utils.ObjectNameEquals(x, Lang.PanelName) && x.IsTargetable, out var o))
        {
            obj = o;
            return true;
        }
        obj = default;
        return false;
    }

    public static long GetRemainingSeconds(this OfflineVesselData data)
    {
        return data.ReturnTime - P.Time;
    }

    internal static AdditionalVesselData GetAdditionalVesselData(this OfflineCharacterData data, string name, VoyageType type)
    {
        if(type == VoyageType.Airship)
        {
            if(!data.AdditionalAirshipData.ContainsKey(name)) data.AdditionalAirshipData[name] = new();
            return data.AdditionalAirshipData[name];
        }
        if(type == VoyageType.Submersible)
        {
            if(!data.AdditionalSubmarineData.ContainsKey(name)) data.AdditionalSubmarineData[name] = new();
            return data.AdditionalSubmarineData[name];
        }
        throw new ArgumentOutOfRangeException(nameof(type));
    }

    internal static void WriteOfflineData()
    {
        //PluginLog.Debug($"WriteOfflineDataSub");
        // HousingManager 本身也要判：它才是先解參考的那一個。
        var housing = HousingManager.Instance();
        if(housing == null) return;
        if(housing->WorkshopTerritory != null && C.OfflineData.TryGetFirst(x => x.CID == Player.CID, out var ocd))
        {
            ocd.WriteOfflineInventoryData();
            {
                var vessels = housing->WorkshopTerritory->Airship;
                var temp = new List<OfflineVesselData>();
                foreach(var x in vessels.Data)
                {
                    var name = x.Name.Read();
                    if(name != "")
                    {
                        temp.Add(new(name, x.ReturnTime));
                        var adata = Data.GetAdditionalVesselData(name, VoyageType.Airship);
                        adata.Level = x.RankId;
                        adata.CurrentExp = x.CurrentExp;
                        adata.NextLevelExp = x.NextLevelExp;
                    }
                }
                if(temp.Count > 0)
                {
                    Data.OfflineAirshipData = temp;
                }
            }
            {
                var vessels = housing->WorkshopTerritory->Submersible;
                var temp = new List<OfflineVesselData>();
                for(var i = 0; i < Math.Min(4, vessels.DataPointers.Length); i++)
                {
                    var vessel = vessels.DataPointers[i].Value;
                    if(vessel == null) continue;
                    var name = vessel->Name.Read();
                    if(name != "")
                    {
                        temp.Add(new(name, vessel->ReturnTime));
                        var adata = Data.GetAdditionalVesselData(name, VoyageType.Submersible);
                        adata.Level = vessel->RankId;
                        adata.NextLevelExp = vessel->NextLevelExp;
                        adata.CurrentExp = vessel->CurrentExp;
                        //PluginLog.Debug("Write offline sub data");
                        // 這裡用 Try 版而不是會丟例外的 GetVesselComponent，理由有兩個：
                        // 1. 本函式在航海面板裡每 100ms 跑一次，且沒有任何呼叫端接例外。
                        // 2. 這四個欄位會被持久化進 OfflineData。四個要嘛全寫要嘛全不寫——
                        //    只寫到一半或寫進 0，等於把「這一瞬間讀不到」固化成「這艘船沒有這個零件」，
                        //    之後的 UI 顯示與換零件計畫都會照著錯的值走。讀不到就留著上一輪的舊值。
                        if(TryGetVesselComponent(i, VoyageType.Submersible, 0, out var part1)
                            && TryGetVesselComponent(i, VoyageType.Submersible, 1, out var part2)
                            && TryGetVesselComponent(i, VoyageType.Submersible, 2, out var part3)
                            && TryGetVesselComponent(i, VoyageType.Submersible, 3, out var part4))
                        {
                            adata.Part1 = (int)part1->ItemId;
                            adata.Part2 = (int)part2->ItemId;
                            adata.Part3 = (int)part3->ItemId;
                            adata.Part4 = (int)part4->ItemId;
                        }
                        adata.Points = vessel->CurrentExplorationPoints.ToArray();
                    }
                }
                if(temp.Count > 0)
                {
                    Data.OfflineSubmarineData = temp;
                }
                Data.NumSubSlots = P.SubmarineUnlockPlanUI.GetNumUnlockedSubs() ?? Data.NumSubSlots;
                /*var curSub = CurrentSubmarine.Get();
                if (curSub != null)
                {
                    var adata = Data.GetAdditionalVesselData(Utils.Read(curSub->Name), VoyageType.Submersible);
                    adata.CurrentExp = curSub->CurrentExp;
                    adata.NextLevelExp = curSub->NextLevelExp;
                }*/
            }
        }
    }

    internal static bool IsRetainerBlockedByVoyage()
    {
        if(C.MultiModeType == MultiModeType.Retainers) return false;
        if(C.DisableRetainerVesselReturn == 0) return false;
        // 多角模式的排程每幀都會問這支；兩層 Where 攤平成迴圈，篩選順序（先看 WorkshopEnabled 再看鎖區）不變。
        foreach(var x in C.OfflineData)
        {
            if(!x.WorkshopEnabled || x.IsLockedOut()) continue;
            if(x.WorkshopEnabled && x.AreAnyEnabledVesselsReturnInNext(C.DisableRetainerVesselReturn * 60)) return true;
        }
        return false;
    }

    internal static string GetSubmarineBuild(this AdditionalVesselData data)
    {
        if(data.Part1 != 0 && data.Part2 != 0 && data.Part3 != 0 && data.Part4 != 0)
        {
            var str = Build.ToIdentifier((ushort)((Items)data.Part1).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part2).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part3).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part4).GetPartId());
            if(str.Length == 8) str = str.Replace("+", "") + "++";
            return " " + str;
        }
        return "";
    }

    internal static (string Text, int ModdedCount) GetSubmarineBuildDisplay(this AdditionalVesselData data)
    {
        if(data.Part1 != 0 && data.Part2 != 0 && data.Part3 != 0 && data.Part4 != 0)
        {
            var str = Build.ToIdentifier((ushort)((Items)data.Part1).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part2).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part3).GetPartId())
                + Build.ToIdentifier((ushort)((Items)data.Part4).GetPartId());
            var moddedCount = str.Count(c => c == '+');
            return (" " + str.Replace("+", ""), moddedCount);
        }
        return ("", 0);
    }

    internal static string GetPlanBuild(this LevelAndPartsData data)
    {
        if(data.Part1 != 0 && data.Part2 != 0 && data.Part3 != 0 && data.Part4 != 0)
        {
            var str = Build.ToIdentifier((ushort)((Items)data.Part1).GetPartId())
                    + Build.ToIdentifier((ushort)((Items)data.Part2).GetPartId())
                    + Build.ToIdentifier((ushort)((Items)data.Part3).GetPartId())
                    + Build.ToIdentifier((ushort)((Items)data.Part4).GetPartId());
            if(str.Length == 8) str = str.Replace("+", "") + "++";
            return " " + str;
        }
        return "";
    }

    internal static VoyageType? DetectAddonType(AtkUnitBase* addon)
    {
        // 🔴 判空要做在取值之前:把 NodeText **整個 Utf8String 複製到區域變數**這個動作本身
        //    就是對毒指標 0xC0 起頭的 0x68 位元組做讀取,炸在那一行,
        //    而不是在後面看起來有判空的 ReadSeString 裡面。所以走 Utils.TryGetNodeText。
        //    取不到就回 null ＝「認不出型別」,與既有的「兩個字串都比不中」同一條路徑。
        if(addon == null) return null;
        if(!Utils.TryGetNodeText(&addon->UldManager, 3, out var text)) return null;
        if(Lang.IsPanelAirship(text))
        {
            return VoyageType.Airship;
        }
        if(Lang.IsPanelSubmersible(text))
        {
            return VoyageType.Submersible;
        }
        return null;
    }

    internal static List<int> GetIsVesselNeedsRepair(string name, VoyageType type, out List<string> log)
    {
        return GetIsVesselNeedsRepair(GetVesselIndexByName(name, type), type, out log);
    }

    internal static List<int> GetIsVesselNeedsRepair(int num, VoyageType type, out List<string> log)
    {
        log = [];
        var ret = new List<int>();

        for(var i = 0; i < 4; i++)
        {
            var slot = GetVesselComponent(num, type, i);
            log.Add($"index: {i}, id: {slot->ItemId}, cond: {slot->Condition}");
            if(slot->ItemId == 0)
            {
                PluginLog.Warning($"Item id for airship component was 0 ({i})");
                continue;
            }
            if(slot->Condition == 0)
            {
                ret.Add(i);
            }
        }
        return ret;
    }


    internal static bool TryGetVesselComponent(int vesselIndex, VoyageType type, int slotIndex, out InventoryItem* component)
    {
        component = null;
        int begin;
        InventoryType itype;
        if(type == VoyageType.Airship)
        {
            begin = 30 + vesselIndex * 5;
            itype = InventoryType.HousingInteriorPlacedItems1;
        }
        else if(type == VoyageType.Submersible)
        {
            begin = vesselIndex * 5;
            itype = InventoryType.HousingInteriorPlacedItems2;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }
        var index = begin + slotIndex;
        var container = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance()->GetInventoryContainer(itype);
        if(container == null) return false;
        // GetInventorySlot 是虛擬函式（進遊戲原生碼），對超界索引的行為未經證實，所以先自己夾。
        // 正常情況下 index 一定在範圍內（vesselIndex 由 GetVesselIndexByName 產生，查不到會丟例外）。
        if(index < 0 || index >= container->Size) return false;
        component = container->GetInventorySlot(index);
        return component != null;
    }

    /// <remarks>
    /// 🔴 讀不到時**丟例外，不回 null**。呼叫端全部拿到指標就直接解參考，回 null 只是把同一個
    /// 解參考往上搬一層；而靜默回退更糟——<see cref="GetIsVesselNeedsRepair"/> 會把「讀不到」
    /// 算成「這個零件不用修」，那是**錯的但看起來合理**的答案，船會帶著壞掉的零件出航。
    /// 同檔的 <see cref="GetVesselIndexByName"/> 對它自己的「查不到」也是丟例外，行為一致。
    /// 需要「讀不到就安靜跳過」語意的呼叫端請改用 <see cref="TryGetVesselComponent"/>。
    /// </remarks>
    internal static InventoryItem* GetVesselComponent(int vesselIndex, VoyageType type, int slotIndex)
    {
        if(!TryGetVesselComponent(vesselIndex, type, slotIndex, out var component))
        {
            throw new InvalidOperationException($"Could not read vessel component: vessel={vesselIndex}, type={type}, slot={slotIndex}");
        }
        return component;
    }

    internal static int GetVesselIndexByName(string name, VoyageType type)
    {
        var index = 0;
        // 讀不到就讓 h 保持 null，落到函式尾端既有的 throw —— 與 WorkshopTerritory 為 null
        // 時的行為完全一致（不用三元：指標與 null 字面值之間沒有隱含轉換，CS0173）。
        WorkshopTerritory* h = null;
        var housing = HousingManager.Instance();
        if(housing != null) h = housing->WorkshopTerritory;
        if(h != null)
        {
            if(type == VoyageType.Airship)
            {
                foreach(var x in h->Airship.Data)
                {
                    if(x.Name.Read() == name)
                    {
                        return index;
                    }
                    else
                    {
                        index++;
                    }
                }
            }
            else if(type == VoyageType.Submersible)
            {
                foreach(var x in h->Submersible.Data)
                {
                    if(x.Name.Read() == name)
                    {
                        return index;
                    }
                    else
                    {
                        index++;
                    }
                }
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(type));
            }
        }
        throw new Exception($"Could not retrieve airship's index: {name}");
    }

    internal static string Seconds2Time(long seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        var dlm = ":";
        if(t.Days > 0)
        {
            return $"{t.Days} days {t.Hours:D2}{dlm}{t.Minutes:D2}{dlm}{t.Seconds:D2}";
        }
        else
        {
            return $"{t.Hours:D2}{dlm}{t.Minutes:D2}{dlm}{t.Seconds:D2}";
        }
    }

    internal static bool AnyEnabledVesselsAvailable(this OfflineCharacterData data)
    {
        return data.AnyEnabledVesselsAvailable(VoyageType.Airship) || data.AnyEnabledVesselsAvailable(VoyageType.Submersible);
    }

    // 多角模式的決策區塊在等當前角色時每幀呼叫；寫成迴圈不配置閉包，仍先看有沒有啟用再問可不可用
    // （IsVesselAvailable 會替沒資料的船建立附加資料，順序不能動）。
    internal static bool AnyEnabledVesselsAvailable(this OfflineCharacterData data, VoyageType type)
    {
        foreach(var x in data.GetVesselData(type))
        {
            if(data.GetEnabledVesselsData(type).Contains(x.Name) && data.IsVesselAvailable(x, type)) return true;
        }
        return false;
    }

    internal static OfflineVesselData GetOfflineVesselData(this OfflineCharacterData data, string name, VoyageType type)
    {
        if(type == VoyageType.Submersible)
        {
            return data.OfflineSubmarineData.FirstOrDefault(x => x.Name == name);
        }
        else if(type == VoyageType.Airship)
        {
            return data.OfflineAirshipData.FirstOrDefault(x => x.Name == name);
        }
        return null;
    }

    /// <remarks>部署頁（開了「等所有部署艇」時）與多角模式排程每幀都會問；列舉比對寫成 is 樣式，
    /// 與 EqualsAny 同一組值，只是不配置陣列、閉包與裝箱。</remarks>
    internal static bool IsVesselAvailable(this OfflineCharacterData data, OfflineVesselData x, VoyageType type, int advanceSeconds = 0)
    {
        return (x.ReturnTime != 0 && x.GetRemainingSeconds() < C.UnsyncCompensation + advanceSeconds)
            ||
            (x.ReturnTime == 0 && data.GetAdditionalVesselData(x.Name, type).VesselBehavior is VesselBehavior.LevelUp or VesselBehavior.Unlock or VesselBehavior.Use_plan or VesselBehavior.Redeploy);
    }

    internal static bool IsVesselNotDeployed(this OfflineVesselData x)
    {
        return x.ReturnTime == 0;
    }

    internal static bool AreAnyEnabledVesselsNotDeployed(this OfflineCharacterData data)
    {
        return AreAnyEnabledVesselsNotDeployed(data, VoyageType.Airship) && AreAnyEnabledVesselsNotDeployed(data, VoyageType.Submersible);
    }

    internal static bool AreAnyEnabledVesselsNotDeployed(this OfflineCharacterData data, VoyageType type)
    {
        var v = data.GetVesselData(type).Where(x => data.IsVesselAvailable(x, type) && data.GetEnabledVesselsData(type).Contains(x.Name));
        if(v.Any(x => x.IsVesselNotDeployed())) return true;
        return false;
    }

    internal static string GetNextCompletedVessel(VoyageType type)
    {
        var data = Data;
        var v = data.GetVesselData(type).Where(x => data.IsVesselAvailable(x, type) && data.GetEnabledVesselsData(type).Contains(x.Name));
        if(v.Any())
        {
            return v.FirstOrDefault(x => x.ReturnTime != 0)?.Name ?? v.First().Name;
        }
        return null;
    }

    internal static bool AreAnyEnabledVesselsReturnInNext(this OfflineCharacterData data, int seconds, bool all = false, bool ignorePerCharaSetting = false)
    {
        return data.AreAnyEnabledVesselsReturnInNext(VoyageType.Airship, seconds, all, ignorePerCharaSetting) || data.AreAnyEnabledVesselsReturnInNext(VoyageType.Submersible, seconds, all, ignorePerCharaSetting);
    }

    internal static bool CheckVesselForWaitTreshold(this OfflineCharacterData data, VoyageType type, int seconds)
    {
        if(C.MultiModeWorkshopConfiguration.MaxMinutesOfWaiting == 0) return true;
        var completedVesselExists = false;
        var upcomingVesselExists = false;
        foreach(var x in data.GetVesselData(type))
        {
            if(x.GetRemainingSeconds() < seconds)
            {
                completedVesselExists = true;
            }
            else if(x.GetRemainingSeconds() < C.MultiModeWorkshopConfiguration.MaxMinutesOfWaiting * 60)
            {
                upcomingVesselExists = true;
            }
        }
        if(completedVesselExists && !upcomingVesselExists) return false;
        return true;
    }

    // 排程與部署頁每幀都會對每個角色呼叫，所以寫成迴圈不配置閉包；判斷、IsVesselAvailable 的呼叫順序
    // 與短路點都與等價的 Where／Any／All 寫法一致（IsVesselAvailable 會替沒資料的船建立附加資料，順序不能動）。
    internal static bool AreAnyEnabledVesselsReturnInNext(this OfflineCharacterData data, VoyageType type, int seconds, bool all = false, bool ignorePerCharaSetting = false)
    {
        if((all || (!ignorePerCharaSetting && data.MultiWaitForAllDeployables)) && data.CheckVesselForWaitTreshold(type, seconds))
        {
            // 即 v.Any() && v.All(...)：先確認至少有一艘啟用中的船，再從頭要求每一艘都可用。
            var anyEnabled = false;
            foreach(var x in data.GetVesselData(type))
            {
                if(data.GetEnabledVesselsData(type).Contains(x.Name))
                {
                    anyEnabled = true;
                    break;
                }
            }
            if(!anyEnabled) return false;
            foreach(var x in data.GetVesselData(type))
            {
                if(!data.GetEnabledVesselsData(type).Contains(x.Name)) continue;
                if(!data.IsVesselAvailable(x, type, seconds)) return false;
            }
            return true;
        }
        else
        {
            foreach(var x in data.GetVesselData(type))
            {
                if(data.IsVesselAvailable(x, type, seconds) && data.GetEnabledVesselsData(type).Contains(x.Name))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool? CanBeSelected(string FullName)
    {
        if(TryGetAddonByName<AtkUnitBase>("AirShipExploration", out var addon) && IsAddonReady(addon))
        {
            var reader = new ReaderAirShipExploration(addon);
            for(var i = 0; i < reader.Destinations.Count; i++)
            {
                var dest = reader.Destinations[i];
                if(dest.NameFull == FullName)
                {
                    return dest.CanBeSelected;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 依名稱點選航線上的一個點位。
    /// 🔴 這個方法對「找不到」與「遊戲判定不可選」兩種情形都是**靜默跳過**的，呼叫端必須看回傳值，不能假設呼叫完就一定選上了。
    /// 🔴 刻意不改流程（跳過、繼續往下走），回傳值只是讓呼叫端能記 log。
    /// </summary>
    /// <param name="statusFlag">遊戲給這個點位的狀態旗標；面板上找不到該點位時是 <see cref="uint.MaxValue"/>。</param>
    internal static RoutePointPickResult SelectRoutePointSafe(string FullOrShortName, out uint statusFlag)
    {
        statusFlag = uint.MaxValue;
        Log($"Requested selection of {FullOrShortName} point.");
        if(TryGetAddonByName<AtkUnitBase>("AirShipExploration", out var addon) && IsAddonReady(addon))
        {
            var reader = new ReaderAirShipExploration(addon);
            Log($"  Reader initialized with {reader.Destinations.Count} destinations: {reader.Destinations.Select(x => $"{x}").Join("\n")}");
            for(var i = 0; i < reader.Destinations.Count; i++)
            {
                var dest = reader.Destinations[i];
                Log($"  Comparing {i} {dest} with {FullOrShortName}");
                if(FullOrShortName.EqualsIgnoreCaseAny(dest.NameFull, dest.NameShort))
                {
                    statusFlag = dest.StatusFlag;
                    Log($"    Found {FullOrShortName}, CanBeSelected = {dest.CanBeSelected}");
                    if(dest.CanBeSelected)
                    {
                        return SelectRoutePointSafe(i) ? RoutePointPickResult.Selected : RoutePointPickResult.NotSelectable;
                    }
                    return RoutePointPickResult.NotSelectable;
                }
                else
                {
                    Log($"    Negative comparison result");
                }
            }
            return RoutePointPickResult.NotFound;
        }
        return RoutePointPickResult.PanelUnavailable;
    }

    /// <summary>
    /// 依索引點選航線上的一個點位。回傳值＝「有沒有真的送出選取」。
    /// ⚠️ 這裡會**重讀一次** reader 再判一次 CanBeSelected，所以呼叫端在上一幀讀到的
    /// 「可選」不保證這裡也成立 —— 兩者不一致時以這裡的回傳值為準。
    /// </summary>
    internal static bool SelectRoutePointSafe(int which)
    {
        Log($"Requested selection of point by ID={which}.");
        if(TryGetAddonByName<AtkUnitBase>("AirShipExploration", out var addon) && IsAddonReady(addon))
        {
            var reader = new ReaderAirShipExploration(addon);
            Log($"  Reader initialized with {reader.Destinations.Count} destinations: {reader.Destinations.Select(x => $"{x}").Join("\n")}");
            if(which >= reader.Destinations.Count) throw new ArgumentOutOfRangeException(nameof(which));
            var dest = reader.Destinations[which];
            Log($"  Destination {dest}");
            if(dest.CanBeSelected)
            {
                VoyageUtils.Log($"  Selecting {dest.NameFull} / {which}");
                if(!P.Memory.SelectRoutePointUnsafe(which))
                {
                    // 守衛擋下(同一扇窗對同一點剛送過)或面板在兩次讀取之間變了:當這次沒送出,交給呼叫端的既有失敗路徑。
                    VoyageUtils.Log($"  Selection of {dest.NameFull} / {which} was not sent this frame");
                    return false;
                }
                return true;
            }
            else
            {
                VoyageUtils.Log($"  Can't select {dest.NameFull} / {which}, skipping");
            }
        }
        return false;
    }
}
