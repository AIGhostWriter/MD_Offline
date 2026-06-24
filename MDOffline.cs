// MDOffline v0.9.7
// v0.5.3: TryEnterMD 에서 SendEnterStoryDungeon 완전 제거 → MirrorDungeonScene 직접 로드
// v0.5.4: content.anchoredPosition=Vector2.zero / InjectPassingNodeIds before SetMap
// v0.5.5: BATTLE 노드 encounterId 901001→2041001 (EVENT→BATTLE 타입 수정)
// v0.5.6: 스크롤 조작 완전 제거 — SetMap이 PlayerToken 위치로 자연스럽게 스크롤
// v0.5.7: UIFrontCanvas 전체 숨김 제거 → 자식 선택 숨김 (StageInfoUIRenewal2 코루틴 오류 수정)
//         DisableUIBlockers 매60프레임→1회만, FadeEffectUIPanel 타겟팅 제거
// v0.5.9: 유닛 JSON에 panicType/isPanic/currentStatus 필드 추가 (흐트러짐 상태 방지)
//         PinchableScrollRect.SetContentLocalScale 패치 → 줌 범위 0.35~0.70 클램핑
// v0.5.8: 테마 1517 battlePool=[] 확인 → encounterType=3 노드는 EVENT (ChoiceEvent)
//         encounterId 2041001-2041004 → 901001-901004 (abnormality-event에 존재하는 EVENT ID)

using BepInEx;
using BepInEx.Unity.IL2CPP;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using Dungeon.Map.Encounter;

namespace MDOffline
{
    [BepInPlugin("com.custom.mdoffline", "MDOffline", "0.8.9")]
    public class MDOfflinePlugin : BasePlugin
    {
        internal static new ManualLogSource? Log;
        internal static readonly string LogPath = Path.Combine(Paths.BepInExRootPath, "MDOfflineURLLog.txt");
        internal static PlayerUnitFormation? CachedFormation;
        internal static object? CachedEgoGiftList = null; // Il2CppSystem.Collections.Generic.List<DungeonMapEgoGift>

        public override void Load()
        {
            Log = base.Log;
            Log.LogInfo("MDOffline v0.5.2 | RepositionSectors로 섹터 화면 중심에 배치");
            File.WriteAllText(LogPath, $"=== MDOffline URL Log [{DateTime.Now}] ===\n");
            var harmony = new Harmony("com.custom.mdoffline");
            harmony.PatchAll(typeof(MDOfflinePlugin).Assembly);
            AddComponent<MDOfflineController>();
        }
    }

    // ── 컨트롤러 ─────────────────────────────────────────────────────────────────
    public class MDOfflineController : MonoBehaviour
    {
        public static MDOfflineController? Instance { get; private set; }
        internal static bool InitCalled = false;

        private bool   _shopUIShown   = false;
        internal bool  _shopExited    = false;  // OnQuit 후 재오픈 방지
        private int    _shopCheckCd   = 0;
        internal static int _playerNodeIndex = 0;  // PlayerToken이 있는 노드 인덱스
        private UnityEngine.GameObject? _shopGO = null;

        // ── 네이티브 FormationUIPanel 열기 ───────────────────────────────────────
        // forBattle=true: MD 전투 노드, false: MD 진입
        internal static bool IsForBattle = false;

        internal void ShowNativeFormationPanel(bool forBattle = false)
        {
            IsForBattle = forBattle;
            try
            {
                // StageBattleFormationPanelData: 저장된 프리셋(#1~#7)을 직접 읽음
                // GetNormalStageData() 사용 → MirrorDungeonProgressBridge 호출 없음 → NRE 없음
                var stageData = forBattle
                    ? Patch_UIButton_OnPointerClick.PendingStageData
                    : Singleton<StaticDataManager>.Instance?.GetDungeonStage(9000003, false, ENTER_STAGE_TYPE.MIRROR_DUNGEON);

                if (stageData == null)
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] stageData null → 직접 진입");
                    if (forBattle) Patch_UIButton_OnPointerClick.StartBattleDirect(null);
                    else           Patch_OnSelectChapter.TryEnterMD();
                    return;
                }

                var emptyConfirm = MainUI.FormationPanelConfirm.GetEmptyData();
                // closeEvent=null → Patch_StageBattleFormationPanelData_Back으로 NRE 방지
                var panelData = new MainUI.StageBattleFormationPanelData(stageData, ENTER_STAGE_TYPE.MIRROR_DUNGEON, emptyConfirm, null!);

                var panels = UnityEngine.Resources.FindObjectsOfTypeAll<MainUI.FormationUIPanel>();
                if (panels == null || panels.Count == 0)
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] FormationUIPanel 인스턴스 없음 → 직접 진입");
                    if (forBattle) Patch_UIButton_OnPointerClick.StartBattleDirect(MDOfflinePlugin.CachedFormation);
                    else           Patch_OnSelectChapter.TryEnterMD();
                    return;
                }
                HideBottomNav();
                panels[0].SetDataOpen(null!, panelData.Cast<MainUI.IFormationPanelData>());
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] FormationUIPanel(StageBattle).SetDataOpen 완료 (forBattle={forBattle})");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogError($"[MDOffline] ShowNativeFormationPanel: {ex.Message}\n{ex.StackTrace}");
                if (forBattle) Patch_UIButton_OnPointerClick.StartBattleDirect(null);
                else           Patch_OnSelectChapter.TryEnterMD();
            }
        }

        internal static UnityEngine.GameObject? BossNodeGO = null;

        // ── 하단 내비게이션 바 (유리창/수감자/운전석/상영관/추출/자판기) 숨김/복원 ──
        private static UnityEngine.GameObject? _bottomNavGO = null;

        internal static void HideBottomNav()
        {
            _bottomNavGO = FindBottomNav();
            if (_bottomNavGO != null && _bottomNavGO.activeSelf)
            {
                _bottomNavGO.SetActive(false);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 하단 내비게이션 숨김: {_bottomNavGO.name}");
            }
        }

        internal static void ShowBottomNav()
        {
            if (_bottomNavGO != null && !_bottomNavGO.activeSelf)
            {
                _bottomNavGO.SetActive(true);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 하단 내비게이션 복원: {_bottomNavGO.name}");
            }
            _bottomNavGO = null;
        }

        private static UnityEngine.GameObject? FindBottomNav()
        {
            // SFX 이름 힌트: event:/SFX/UI/EIM/009_MainUI_DownPanel_a_v1
            // [Canvas]RatioMainUI/[Rect]PanelRoot/[UIPanel]LowerControlUIPanel(Clone)
            var go = GameObject.Find("[Canvas]RatioMainUI/[Rect]PanelRoot/[UIPanel]LowerControlUIPanel(Clone)");
            if (go != null) return go;
            // Clone 제거된 이름 폴백
            go = GameObject.Find("[Canvas]RatioMainUI/[Rect]PanelRoot/[UIPanel]LowerControlUIPanel");
            if (go != null) return go;
            MDOfflinePlugin.Log?.LogWarning("[MDOffline] 하단 내비게이션 GO 탐색 실패");
            return null;
        }

        // BattleScene 진입 시 EGO 기프트 목록 버튼 활성화
        // [Button]EgoGiftList는 미러던전 전투에서만 활성화되므로 수동으로 SetActive
        // 성공하면 true 반환 (반복 시도 종료)
        private static bool ActivateEgoGiftButton()
        {
            try
            {
                const string path = "[Script]BattleUIRoot/[Canvas]PerspectiveUI/SafeArea/[Script]EvilStockController"
                                  + "/[Rect]ActiveControl/[Rect]Pivot_Right/[Rect]DanteAb_KillCount_MDButton"
                                  + "/MirrorDungeonIcon/[Button]EgoGiftList";
                var go = GameObject.Find(path);
                if (go == null) return false;
                if (!go.activeSelf)
                {
                    go.SetActive(true);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] [Button]EgoGiftList 활성화 완료");
                }
                return true;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] ActivateEgoGiftButton: {ex.Message}");
                return false;
            }
        }
        private string _status      = "";
        private float  _statusTtl  = 0f;
        private string _prevScene  = "";
        private int    _initDelay  = 0;
        private bool   _inMD       = false;
        private bool   _uiFixed    = false;
        private int    _egoGiftCheckCd  = 0;
        internal static bool PendingEgoGiftActivation = false;

        private void Awake()
        {
            Instance   = this;
            _prevScene = SceneManager.GetActiveScene().name;
            MDOfflinePlugin.Log?.LogInfo("[MDOffline] Controller 초기화");
        }

        private void Update()
        {
            if (_statusTtl > 0f) _statusTtl -= Time.deltaTime;

            string current = SceneManager.GetActiveScene().name;
            if (current != _prevScene)
            {
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 씬 변경: \"{_prevScene}\" → \"{current}\"");
                _prevScene = current;

                if (current == "MirrorDungeonScene")
                {
                    InitCalled  = false;
                    _inMD       = true;
                    _uiFixed    = false;
                    _initDelay  = 30;
                }
                else
                {
                    _inMD             = false;
                    _uiFixed          = false;
                    _shopUIShown      = false;
                    _shopExited       = false;
                    _shopGO           = null;
                    _playerNodeIndex  = 0;
                    Patch_ShopItemSlot_Initilize.ResetPurchased();
                }
            }

            if (_initDelay > 0)
            {
                _initDelay--;
                if (_initDelay == 0)
                    TryFallbackInit();
            }

            if (PendingEgoGiftActivation)
            {
                if (--_egoGiftCheckCd <= 0)
                {
                    _egoGiftCheckCd = 30;
                    if (ActivateEgoGiftButton())
                        PendingEgoGiftActivation = false;
                }
            }

            if (_inMD)
            {
                if (!_uiFixed && InitCalled)
                {
                    DisableUIBlockers();
                    HideUIFrontCanvas();
                    CenterViewportOnNodes();
                    _uiFixed = true;
                }

                // MIRROR_SHOP 감지 → ShopUI 자동 활성화 (60프레임마다 체크)
                if (--_shopCheckCd <= 0)
                {
                    _shopCheckCd = 60;
                    TryOpenShopUI();
                }
            }
        }

        public void SetShopExited(bool v) => _shopExited = v;

        // 상점 종료 후 맵 갱신: passingNodeIds=[2] + SetMap(0) → BOSS 노드 잠금 해제
        public void RefreshMapAfterShopExit()
        {
            try
            {
                // SHOP(1)이 클리어됐으므로 다음 진입 가능 노드는 BOSS(2)
                Patch_MirrorDungeonManager_Init.InjectPassingNodeIds(new[] { 2 });
                var mgr = UnityEngine.Object.FindObjectOfType<Dungeon.Mirror.MirrorDungeonManager>();
                if (mgr != null)
                {
                    mgr.SetMap(0);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] SetMap(0) 재호출 — BOSS 노드 해제");
                }

                // PlayerToken을 SHOP(nid=1) 위치로 이동 → "상점 클리어, BOSS가 다음" 시각화
                _playerNodeIndex = 1;
                CenterViewportOnNodes();

                // 노드 상태 갱신: SHOP 잠금 + BOSS 해제
                UpdateNodeStatesAfterShopExit();
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] RefreshMapAfterShopExit: {ex.Message}");
            }
        }

        // 상점 종료 후: SHOP 클릭 차단 + BOSS 클릭 해제
        static void UpdateNodeStatesAfterShopExit()
        {
            try
            {
                var sr = GameObject.Find("MirrorDungeonFloorUI_ScrollRect")
                    ?.GetComponent<UnityEngine.UI.ScrollRect>();
                if (sr?.content == null) return;

                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                int sectorCount = 0;
                for (int i = 0; i < sr.content.childCount; i++)
                {
                    var ch = sr.content.GetChild(i);
                    if (ch == null || !ch.name.Contains("SectorUI") || ch.childCount == 0) continue;
                    sectorCount++;

                    if (sectorCount == 2) // SHOP 섹터
                    {
                        for (int j = 0; j < ch.childCount; j++)
                        {
                            var node = ch.GetChild(j);
                            if (node == null || !node.name.Contains("NodeUI")) continue;

                            SetNodeBtnState(node.gameObject, disable: true, bf);

                            // 시각적 잠금 오버레이
                            foreach (var t in node.GetComponentsInChildren<UnityEngine.Transform>(true))
                                if (t.name == "[Image]NotAbleClick") { t.gameObject.SetActive(true); break; }

                            MDOfflinePlugin.Log?.LogInfo("[MDOffline] SHOP 잠금 (btn_node.SetDisabled)");
                            break;
                        }
                    }
                    else if (sectorCount == 3) // BOSS 섹터
                    {
                        // Fog 숨기기 (레이캐스트 차단 제거)
                        for (int j = 0; j < ch.childCount; j++)
                        {
                            var child = ch.GetChild(j);
                            if (child != null && child.name.Contains("Fog"))
                                child.gameObject.SetActive(false);
                        }

                        for (int j = 0; j < ch.childCount; j++)
                        {
                            var node = ch.GetChild(j);
                            if (node == null || !node.name.Contains("NodeUI")) continue;

                            // Door 숨기기 (잠금 오버레이 제거)
                            foreach (var t in node.GetComponentsInChildren<UnityEngine.Transform>(true))
                                if (t.name == "[Rect]Door") { t.gameObject.SetActive(false); break; }

                            SetNodeBtnState(node.gameObject, disable: false, bf);

                            MDOfflinePlugin.Log?.LogInfo("[MDOffline] BOSS 해제 (Door 숨김 + btn_node.SetDefault)");
                            break;
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] UpdateNodeStates: {ex.Message}");
            }
        }

        // MirrorDungeonNodeUI의 btn_node.SetDisabled() / SetDefault() 호출
        static void SetNodeBtnState(GameObject nodeGO, bool disable, BindingFlags bf)
        {
            try
            {
                var comps = nodeGO.GetComponents<UnityEngine.Component>();
                foreach (var comp in comps)
                {
                    if (comp == null) continue;
                    var il2t = comp.GetIl2CppType();
                    if (il2t == null) continue;
                    if (!il2t.FullName.Contains("MirrorDungeonNodeUI") || il2t.FullName.Contains("Raycast")) continue;

                    var nodeUI = new Dungeon.Mirror.Map.UI.MirrorDungeonNodeUI(comp.Pointer);
                    var btn    = nodeUI.btn_node;
                    if (btn == null) return;

                    var interactProp = btn.GetType().GetProperty("interactable", bf);
                    interactProp?.SetValue(btn, !disable);

                    var methodName = disable ? "SetDisabled" : "SetDefault";
                    btn.GetType().GetMethod(methodName, bf)?.Invoke(btn, null);
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] btn.interactable={!disable} + {methodName}() on {nodeGO.name}");

                    // BOSS 활성화 시 GO 저장 → OnPointerClick 패치에서 TryMoveToHere 강제 호출
                    if (!disable) MDOfflineController.BossNodeGO = nodeGO;

                    return;
                }
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetNodeBtnState: MirrorDungeonNodeUI 컴포넌트 없음 on {nodeGO.name}");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetNodeBtnState: {ex.Message}");
            }
        }

        // ── MIRROR_SHOP UI 자동 활성화 ─────────────────────────────────────────
        private void TryOpenShopUI()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var bf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

                var udmType    = asm.GetType("UserDataManager");
                var singletonT = asm.GetType("Singleton`1")!.MakeGenericType(udmType!);
                var udm        = singletonT.GetProperty("Instance", bf)?.GetValue(null);
                var saveData   = udmType?.GetProperty("MirrorDungeonSaveData", bf)?.GetValue(udm);
                if (saveData == null) return;

                var enc    = saveData.GetType().GetMethod("GetCurrentEncounter", bf)?.Invoke(saveData, null);
                if (enc == null) return;
                int encVal = (int)enc.GetType().GetField("value__")!.GetValue(enc)!;

                if (encVal == 10 && !_shopExited) // MIRROR_SHOP
                {
                    // 매 체크마다 NotAbleClick 오버레이 강제 비활성화 (UI 갱신 후 재출현 방지)
                    if (_shopGO != null)
                    {
                        try
                        {
                            foreach (var tr in _shopGO.GetComponentsInChildren<UnityEngine.Transform>(true))
                                if (tr.name == "[Image]NotAbleClick" && tr.gameObject.activeSelf)
                                    tr.gameObject.SetActive(false);
                        }
                        catch { }
                    }

                    // GO 캐시가 없으면 한 번만 FindObjectsOfTypeAll
                    if (_shopGO == null)
                    {
                        var allObjs = UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.GameObject>();
                        foreach (var go in allObjs)
                        {
                            if (go.name == "MirrorDungeonShopUI_Season5") { _shopGO = go; break; }
                        }
                        if (_shopGO == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] ShopUI GO 찾지 못함"); return; }
                        MDOfflinePlugin.Log?.LogInfo("[MDOffline] ShopUI GO 캐시 완료");
                    }

                    // 매 체크마다: 비활성이면 켜고, alpha=1 강제 (DOTween이 덮어써도 계속 복원)
                    if (!_shopGO.activeSelf)
                    {
                        _shopGO.SetActive(true);
                        MDOfflinePlugin.Log?.LogInfo("[MDOffline] ShopUI SetActive(true)");
                        // 블랙 이미지 해제 (최초 1회만)
                        if (!_shopUIShown)
                        {
                            try
                            {
                                var mgr = UnityEngine.Object.FindObjectOfType<Dungeon.Mirror.MirrorDungeonManager>();
                                if (mgr != null) mgr.SetBlackIamgeActive(false);
                            }
                            catch { }
                            // 페이드 오버레이 제거
                            try
                            {
                                var all = UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.GameObject>();
                                foreach (var g in all)
                                    if (g.name == "UIPanel_UniTaskFadeEffectUIPanel" && g.activeSelf)
                                    { g.SetActive(false); break; }
                            }
                            catch { }
                            // CanvasGroup alpha=1 — 최초 1회만 (이후는 게임 자체 페이드아웃에 맡김)
                            try
                            {
                                var cgs = _shopGO.GetComponentsInChildren<UnityEngine.CanvasGroup>(true);
                                foreach (var cg in cgs) { cg.alpha = 1f; cg.blocksRaycasts = true; cg.interactable = true; }
                            }
                            catch { }
                            // EgoGiftInventoryPanel 활성화
                            try
                            {
                                foreach (var t in _shopGO.GetComponentsInChildren<UnityEngine.Transform>(true))
                                    if (t.name == "EgoGiftInventoryPanel") { t.gameObject.SetActive(true); break; }
                            }
                            catch { }
                            _shopUIShown = true;
                            // NotAbleClick 오버레이 전체 비활성화
                            try
                            {
                                foreach (var tr in _shopGO.GetComponentsInChildren<UnityEngine.Transform>(true))
                                    if (tr.name == "[Image]NotAbleClick") tr.gameObject.SetActive(false);
                            }
                            catch { }
                            // OpenAsServerData로 상점 데이터 초기화
                            TryCallOpenAsServerData();
                        }
                    }
                }
                else
                {
                    _shopUIShown = false;
                    _shopGO      = null;
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TryOpenShopUI 예외: {ex.Message}"); }
        }

        // ── OpenAsServerData 호출: 상점 컨트롤러에 ShopModel 주입 ─────────────
        private void TryCallOpenAsServerData()
        {
            try
            {
                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var mgr = UnityEngine.Object.FindObjectOfType<Dungeon.Mirror.MirrorDungeonManager>();
                if (mgr == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] OpenAsServerData: MirrorDungeonManager null"); return; }

                object? proc = null;
                foreach (var p in typeof(Dungeon.Mirror.MirrorDungeonManager).GetProperties(bf))
                {
                    if (p.Name.Contains("rocessor") || p.Name.Contains("proc"))
                    {
                        proc = p.GetValue(mgr);
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] processor prop: {p.Name} = {(proc == null ? "null" : proc.GetType().Name)}");
                        break;
                    }
                }
                if (proc == null)
                {
                    foreach (var f in typeof(Dungeon.Mirror.MirrorDungeonManager).GetFields(bf))
                    {
                        if (f.Name.Contains("rocessor") || f.Name.Contains("proc"))
                        {
                            proc = f.GetValue(mgr);
                            MDOfflinePlugin.Log?.LogInfo($"[MDOffline] processor field: {f.Name} = {(proc == null ? "null" : proc.GetType().Name)}");
                            break;
                        }
                    }
                }
                if (proc == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] OpenAsServerData: processor null"); return; }

                var getShopM = typeof(MirrorDungeonProcessor).GetMethod("GetShopModel", bf)
                            ?? proc.GetType().GetMethod("GetShopModel", bf);
                var model = getShopM?.Invoke(proc, null);
                if (model == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] OpenAsServerData: GetShopModel null"); return; }
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] GetShopModel: {model.GetType().Name}");

                var ctrl = _shopGO!.GetComponent<Dungeon.Shop.MirrorDungeonShopUIController_Season5>();
                if (ctrl == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] OpenAsServerData: ShopUIController null"); return; }

                // ── Initialize 먼저 호출 (EgoGiftListPopup 등 주입) ──────────────
                // 정상 게임 흐름: Initialize → OpenAsServerData 순서
                // 오프라인에서 Initialize가 호출되지 않으면 egoGiftListPopup=null → CreateShopProductDataList에서 EGO 슬롯 0개
                var asm   = typeof(Server.HttpApiRequester).Assembly;
                var baseT = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIController");
                var initM = (baseT ?? (Type)typeof(Dungeon.Shop.MirrorDungeonShopUIController_Season5))
                                .GetMethod("Initialize", bf);
                if (initM != null)
                {
                    var ps        = initM.GetParameters();
                    var initArgs  = new object?[ps.Length];
                    var childComps = _shopGO.GetComponentsInChildren<MonoBehaviour>(true);
                    var allComps   = UnityEngine.Resources.FindObjectsOfTypeAll<MonoBehaviour>();

                    for (int i = 0; i < ps.Length; i++)
                    {
                        string tn = ps[i].ParameterType.Name;
                        if (tn.StartsWith("Action") || tn.StartsWith("Func")) { initArgs[i] = null; continue; }
                        bool found = false;
                        foreach (var c in childComps)
                            if (c.GetType().Name == tn) { initArgs[i] = c; found = true; break; }
                        if (!found)
                            foreach (var c in allComps)
                                if (c.GetType().Name == tn) { initArgs[i] = c; found = true; break; }
                        if (!found)
                            MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Initialize param [{i}] {tn}: not found (null)");
                    }
                    try
                    {
                        initM.Invoke(ctrl, initArgs);
                        var argLog = new System.Text.StringBuilder();
                        for (int i = 0; i < initArgs.Length; i++) { if (i > 0) argLog.Append(", "); argLog.Append(initArgs[i] == null ? "null" : initArgs[i]!.GetType().Name); }
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Initialize({argLog})");
                    }
                    catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Initialize 실패: {(ex.InnerException ?? ex).Message}"); }
                }
                else
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] Initialize 메서드 없음");
                }

                var openM = typeof(Dungeon.Shop.MirrorDungeonShopUIController_Season5).GetMethod("OpenAsServerData", bf)
                         ?? ctrl.GetType().GetMethod("OpenAsServerData", bf);
                openM?.Invoke(ctrl, new object[] { false, false, model });
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] OpenAsServerData 호출 완료");
                Patch_MirrorDungeonManager_Init.SetCostMax();
                Patch_ShopItemSlot_Initilize.InjectAllEgoGifts();
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException ?? ex;
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TryCallOpenAsServerData: {inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}");
            }
        }

        // ── UI 블로커 제거 ──────────────────────────────────────────────────────
        internal static void DisableUIBlockers()
        {
            try
            {
                var blocker = GameObject.Find("Image_hideWhenBattleResultUI");
                if (blocker != null && blocker.activeSelf)
                {
                    blocker.SetActive(false);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] Image_hideWhenBattleResultUI 비활성화");
                }

                foreach (var n in new[] { "FX_Scene_FadeIn(Clone)", "FX_Scene_FadeOut(Clone)" })
                {
                    var go = GameObject.Find(n);
                    if (go != null && go.activeSelf)
                    {
                        go.SetActive(false);
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] {n} 비활성화");
                    }
                }

                // Background Canvas는 비활성 상태이므로 Find로 못 찾음 → All 탐색
                foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                {
                    if (go.name == "Background Canvas" && !go.activeSelf)
                    {
                        go.SetActive(true);
                        // Map Canvas(sortingOrder=1) 뒤에 배치 → 배경이 맵을 덮지 않도록
                        var bgCanvas = go.GetComponent<Canvas>();
                        if (bgCanvas != null) bgCanvas.sortingOrder = -1;
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Background Canvas 활성화 (sortingOrder={bgCanvas?.sortingOrder})");
                    }
                    // 네트워크 오류 다이얼로그 비활성화
                    if ((go.name == "NetworkingUI" || go.name == "AddressableNetworkingUI") && go.activeSelf)
                    {
                        go.SetActive(false);
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] {go.name} 비활성화");
                    }
                }
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] DisableUIBlockers: {ex.Message}");
            }
        }

        // ── MD 맵을 가리는 특정 오버레이 숨김 ─────────────────────────────────────
        // [Script]UIFrontCanvas 전체를 숨기면 안됨:
        //   → [UIPanel]StageInfoUIRenewal2 등 MD에 필요한 패널이 그 안에 있어
        //     노드 클릭 시 StartCoroutine이 inactive 오브젝트 에러를 발생시킴
        // 대신 맵을 가리는 개별 요소만 숨긴다.
        internal static void HideUIFrontCanvas()
        {
            try
            {
                // AbStoryPopup은 MD 맵 위를 덮는 스토리 팝업 — 개별적으로 숨김
                var abPopup = GameObject.Find("[Trigger]AbStoryPopup");
                if (abPopup != null && abPopup.activeSelf)
                {
                    abPopup.SetActive(false);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] AbStoryPopup 숨김");
                }

                // UIFrontCanvas가 활성이면, MD 맵 관련 패널을 제외한 오버레이 자식들을 숨김
                var frontCanvas = GameObject.Find("[Script]UIFrontCanvas");
                if (frontCanvas == null || !frontCanvas.activeSelf) return;

                // MD에 필요하지 않은 자식 이름 목록 (맵을 가리는 것들)
                var hideChildren = new[] {
                    "UnitInformationCanvas", "UnitInformation",
                    "StageResultUI", "StageSelectUI",
                    "FormationUI", "MainMenuUI",
                    "[Trigger]AbStoryPopup"
                };
                int hiddenCount = 0;
                var t = frontCanvas.transform;
                for (int i = 0; i < t.childCount; i++)
                {
                    var child = t.GetChild(i);
                    foreach (var name in hideChildren)
                    {
                        if (child.name.Contains(name) && child.gameObject.activeSelf)
                        {
                            child.gameObject.SetActive(false);
                            hiddenCount++;
                            MDOfflinePlugin.Log?.LogInfo($"[MDOffline] UIFrontCanvas 자식 숨김: {child.name}");
                        }
                    }
                }
                if (hiddenCount == 0)
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] UIFrontCanvas 자식 중 숨길 것 없음");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] HideUIFrontCanvas: {ex.Message}");
            }
        }

        // ── 섹터를 화면에 보이는 content 위치로 재배치 ───────────────────────────
        // ── SetMap 후 계층 구조 전체 진단 로그 ────────────────────────────────────
        internal static void LogMapHierarchy()
        {
            try
            {
                var sr = GameObject.Find("MirrorDungeonFloorUI_ScrollRect")
                    ?.GetComponent<UnityEngine.UI.ScrollRect>();
                if (sr?.content == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] content null"); return; }

                var ap  = sr.content.anchoredPosition;
                var piv = sr.content.pivot;
                var sd  = sr.content.sizeDelta;
                var sc  = sr.content.localScale;
                MDOfflinePlugin.Log?.LogInfo(
                    $"[MAP] content: ap=({ap.x:F1},{ap.y:F1}) pivot=({piv.x:F2},{piv.y:F2}) " +
                    $"sizeDelta=({sd.x:F0},{sd.y:F0}) scale=({sc.x:F2},{sc.y:F2})");

                for (int i = 0; i < sr.content.childCount; i++)
                {
                    var ch = sr.content.GetChild(i);
                    if (ch == null) continue;
                    var rt = ch.GetComponent<RectTransform>();
                    var cAp = rt?.anchoredPosition ?? Vector2.zero;
                    MDOfflinePlugin.Log?.LogInfo(
                        $"[MAP]   [{i}] \"{ch.name}\" ap=({cAp.x:F0},{cAp.y:F0}) children={ch.childCount}");

                    // SectorUI 자식까지 출력
                    if (ch.name.Contains("SectorUI") && ch.childCount > 0)
                    {
                        for (int ni = 0; ni < ch.childCount; ni++)
                        {
                            var node = ch.GetChild(ni);
                            if (node == null) continue;
                            var nrt = node.GetComponent<RectTransform>();
                            var nAp = nrt?.anchoredPosition ?? Vector2.zero;
                            MDOfflinePlugin.Log?.LogInfo(
                                $"[MAP]     [{ni}] \"{node.name}\" ap=({nAp.x:F0},{nAp.y:F0}) ch={node.childCount}");
                            // 노드 자식 이름 (ImageCollection 위치 파악)
                            for (int ci = 0; ci < node.childCount; ci++)
                            {
                                var grandch = node.GetChild(ci);
                                if (grandch == null) continue;
                                var grt = grandch.GetComponent<RectTransform>();
                                var sdX = grt != null ? grt.sizeDelta.x : 0f;
                                var sdY = grt != null ? grt.sizeDelta.y : 0f;
                                MDOfflinePlugin.Log?.LogInfo(
                                    $"[MAP]       [{ci}] \"{grandch.name}\" sd=({sdX:F0},{sdY:F0})");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] LogMapHierarchy: {ex.Message}"); }
        }

        // ── 섹터 X/Y 재배치 + viewport 중앙 조정 ─────────────────────────────────
        // 문제: 게임이 랜덤맵 포맷 f/s로 섹터를 X=3300~5700(2400px) 범위에 배치
        //        → pan 시 viewport(3000px) 밖으로 나가면 RectMask2D가 클리핑
        // content.lossyScale≈0.02이므로 200px 간격은 world 4 units → 노드(12 units)보다 작아 겹침
        // xStep=1200px → world 24 units 간격 → 노드 크기의 2배로 충분히 분리됨
        // 섹터 내 LayoutGroup도 비활성화해야 노드 Y를 우리가 제어 가능
        // v0.6.9 공식 유지 + 섹터 가로 재배치 (SD 변경 없음)
        // SetMap이 세로로 쌓아놓은 섹터들을 1200px 간격 가로 배열로 전환
        internal static void CenterViewportOnNodes()
        {
            try
            {
                var sr = GameObject.Find("MirrorDungeonFloorUI_ScrollRect")
                    ?.GetComponent<UnityEngine.UI.ScrollRect>();
                if (sr?.content == null) return;

                FixImageCollections(sr.content);

                // content LayoutGroup 비활성화 (섹터 위치 덮어쓰기 방지)
                var lg = sr.content.GetComponent<UnityEngine.UI.LayoutGroup>();
                if (lg != null) lg.enabled = false;

                // 유효 섹터 수집 (v0.6.9: childCount > 0)
                var sectors = new System.Collections.Generic.List<RectTransform>();
                for (int i = 0; i < sr.content.childCount; i++)
                {
                    var ch = sr.content.GetChild(i);
                    if (ch == null || !ch.name.Contains("SectorUI") || ch.childCount == 0) continue;
                    var rt = ch.GetComponent<RectTransform>();
                    if (rt == null) continue;

                    // Clone 섹터 Mask/CSF 비활성화
                    foreach (var rm in rt.GetComponentsInChildren<UnityEngine.UI.RectMask2D>(true))
                        rm.enabled = false;
                    foreach (var m in rt.GetComponentsInChildren<UnityEngine.UI.Mask>(true))
                        m.enabled = false;
                    foreach (var csf in rt.GetComponentsInChildren<UnityEngine.UI.ContentSizeFitter>(true))
                        csf.enabled = false;

                    sectors.Add(rt);
                }

                if (sectors.Count == 0) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] 유효 섹터 없음"); return; }

                // 섹터 LayoutGroup 비활성화 (자동 재배치 방지)
                foreach (var sec in sectors)
                    foreach (var lg2 in sec.GetComponentsInChildren<UnityEngine.UI.LayoutGroup>(true))
                        lg2.enabled = false;

                // NodeUI를 최종 승인된 월드 위치에 직접 배치
                var nodeWorldTargets = new Vector3[]
                {
                    new Vector3(-22.6514f, 2.4352f, 90.0343f),  // START
                    new Vector3(  5.8612f, 2.4352f, 90.0343f),  // SHOP
                    new Vector3( 39.9188f, 2.4352f, 90.0343f),  // BOSS
                };
                float ptYOffset = 5.8650f - 2.4352f; // PlayerToken은 노드보다 이 만큼 위
                var ptWorldTarget = nodeWorldTargets[_playerNodeIndex] + new Vector3(0, ptYOffset, 0);

                int nodeIdx = 0;
                foreach (var sec in sectors)
                {
                    if (nodeIdx >= nodeWorldTargets.Length) break;
                    for (int ni = 0; ni < sec.childCount; ni++)
                    {
                        var nch = sec.GetChild(ni);
                        if (nch == null || !nch.name.Contains("NodeUI")) continue;
                        nch.position = nodeWorldTargets[nodeIdx];
                        MDOfflinePlugin.Log?.LogInfo(
                            $"[MDOffline] NodeUI[{nodeIdx}] → {nodeWorldTargets[nodeIdx]}");
                        nodeIdx++;
                        break;
                    }
                }

                // PlayerToken을 START 노드 위치로 이동
                for (int i = 0; i < sr.content.childCount; i++)
                {
                    var ch = sr.content.GetChild(i);
                    if (ch == null || !ch.name.Contains("Player")) continue;
                    ch.position = ptWorldTarget;
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] PlayerToken → {ptWorldTarget}");
                    break;
                }

                // UnusedLines: 연결 화살표 2개 배치 + 나머지 숨김
                for (int ci = 0; ci < sr.content.childCount; ci++)
                {
                    var ch2 = sr.content.GetChild(ci);
                    if (ch2 == null || ch2.name != "UnusedLines") continue;

                    // START→SHOP, SHOP→BOSS 연결선 설정
                    var connections = new (int from, int to)[] { (0, 1), (1, 2) };
                    int lineUsed = 0;

                    for (int li = 0; li < ch2.childCount; li++)
                    {
                        var line = ch2.GetChild(li);
                        if (line == null) continue;

                        if (lineUsed < connections.Length)
                        {
                            var (from, to) = connections[lineUsed];
                            var fromPos = nodeWorldTargets[from];
                            var toPos   = nodeWorldTargets[to];
                            var midPos  = (fromPos + toPos) * 0.5f;

                            line.position = midPos;
                            line.localEulerAngles = UnityEngine.Vector3.zero; // 수평 강제

                            var lrt = line.GetComponent<RectTransform>();
                            if (lrt != null)
                            {
                                float worldDist   = UnityEngine.Vector3.Distance(fromPos, toPos);
                                float contentDist = worldDist / 0.02f;
                                lrt.sizeDelta = new Vector2(contentDist, lrt.sizeDelta.y);
                            }

                            line.gameObject.SetActive(true);
                            MDOfflinePlugin.Log?.LogInfo(
                                $"[MDOffline] Arrow[{lineUsed}] {fromPos}→{toPos}");
                            lineUsed++;
                        }
                        else
                        {
                            // 나머지 라인 비활성화
                            if (line.gameObject.activeSelf)
                                line.gameObject.SetActive(false);
                        }
                    }
                    break;
                }

                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] NodeUI {nodeIdx}개 배치 완료");
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] CenterViewportOnNodes: {ex.Message}"); }
        }

        static void MovePlayerTokenToStart(Transform content)
        {
            try
            {
                // 첫 번째 유효 섹터(MirrorDungeonNodeUI 보유) AP를 PlayerToken 위치로 사용
                RectTransform? startSector = null;
                for (int i = 0; i < content.childCount && startSector == null; i++)
                {
                    var sector = content.GetChild(i);
                    if (sector == null || !sector.name.Contains("SectorUI")) continue;
                    for (int ni = 0; ni < sector.childCount; ni++)
                    {
                        var node = sector.GetChild(ni);
                        if (node != null && node.name.Contains("MirrorDungeonNodeUI"))
                        { startSector = sector.GetComponent<RectTransform>(); break; }
                    }
                }
                if (startSector == null) return;

                for (int i = 0; i < content.childCount; i++)
                {
                    var ch = content.GetChild(i);
                    if (ch == null || !ch.name.Contains("Player")) continue;
                    ch.GetComponent<RectTransform>().anchoredPosition = startSector.anchoredPosition;
                    break;
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] MovePlayerToken: {ex.Message}"); }
        }

        // ── ImageCollection sizeDelta 재귀 수정 ──────────────────────────────────
        static void FixImageCollections(Transform parent, int depth = 0)
        {
            if (depth > 5 || parent == null) return;
            for (int i = 0; i < parent.childCount; i++)
            {
                var ch = parent.GetChild(i);
                if (ch == null) continue;
                if (ch.name.Contains("ImageCollection"))
                {
                    var rt = ch.GetComponent<RectTransform>();
                    if (rt != null && rt.sizeDelta.x < 1f)
                    {
                        rt.sizeDelta = new Vector2(512f, 512f);
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] ImageCollection 수정: {ch.name}");
                    }
                }
                FixImageCollections(ch, depth + 1);
            }
        }

        // ── FloorScrollRect 전체화면 스트레치 + 스크롤 초기화 ──────────────────
        internal static void SetupFloorScrollRect()
        {
            try
            {
                var go = GameObject.Find("MirrorDungeonFloorUI_ScrollRect");
                if (go == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] FloorScrollRect not found"); return; }
                var rt = go.GetComponent<RectTransform>();
                if (rt == null) return;
                rt.anchorMin        = Vector2.zero;
                rt.anchorMax        = Vector2.one;
                rt.offsetMin        = Vector2.zero;
                rt.offsetMax        = Vector2.zero;
                rt.anchoredPosition = Vector2.zero;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] FloorScrollRect 스트레치 완료 (size={rt.rect.size})");

                var sr = go.GetComponent<UnityEngine.UI.ScrollRect>();
                if (sr?.content != null)
                {
                    var csf = sr.content.GetComponent<UnityEngine.UI.ContentSizeFitter>();
                    if (csf != null) csf.enabled = false;
                    // LayoutGroup이 있으면 섹터 anchoredPosition을 매 프레임 덮어씌움 → 비활성화
                    var lg = sr.content.GetComponent<UnityEngine.UI.LayoutGroup>();
                    if (lg != null) { lg.enabled = false; MDOfflinePlugin.Log?.LogInfo($"[MDOffline] LayoutGroup({lg.GetType().Name}) 비활성화"); }
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] SetupScroll: content.sizeDelta={sr.content.sizeDelta}");
                }
                // 자식 포함 모든 RectMask2D / Mask 비활성화 → 계층 어디서든 Culling 원천 차단
                var rectMasks = go.GetComponentsInChildren<UnityEngine.UI.RectMask2D>(true);
                foreach (var rm in rectMasks) rm.enabled = false;
                var masks = go.GetComponentsInChildren<UnityEngine.UI.Mask>(true);
                foreach (var m in masks) m.enabled = false;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 마스크 전체 비활성화 (RectMask2D={rectMasks.Length}, Mask={masks.Length})");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetupFloorScrollRect: {ex.Message}");
            }
        }

        // ── SetMap 전 UnusedNodes 풀에 노드 UI 클론 추가 ────────────────────────
        // 풀에 2개만 있어서 7노드 중 5개가 New Game Object(빈 오브젝트)가 됐던 문제 수정
        internal static void PrePopulateNodePool()
        {
            try
            {
                var sr = GameObject.Find("MirrorDungeonFloorUI_ScrollRect")
                    ?.GetComponent<UnityEngine.UI.ScrollRect>();
                if (sr?.content == null) return;

                Transform? unusedNodes = null;
                for (int i = 0; i < sr.content.childCount; i++)
                {
                    if (sr.content.GetChild(i).name == "UnusedNodes")
                    { unusedNodes = sr.content.GetChild(i); break; }
                }
                if (unusedNodes == null)
                { MDOfflinePlugin.Log?.LogWarning("[MDOffline] UnusedNodes GO 없음"); return; }

                int before = unusedNodes.childCount;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] PrePopulateNodePool: 현재={before}개");

                if (before == 0)
                { MDOfflinePlugin.Log?.LogWarning("[MDOffline] UnusedNodes 이미 비어있음 (Init이 먼저 소비)"); return; }

                var proto  = unusedNodes.GetChild(0).gameObject;
                int needed = Math.Max(0, 10 - before); // 10개 확보
                for (int i = 0; i < needed; i++)
                {
                    var clone = GameObject.Instantiate(proto, unusedNodes);
                    clone.SetActive(false);
                }
                MDOfflinePlugin.Log?.LogInfo(
                    $"[MDOffline] PrePopulateNodePool: {needed}개 클론 추가 → 총{unusedNodes.childCount}개");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] PrePopulateNodePool: {ex.Message}");
            }
        }

        // ── Fallback Init ────────────────────────────────────────────────────────
        private void TryFallbackInit()
        {
            if (InitCalled) { MDOfflinePlugin.Log?.LogInfo("[MDOffline] Fallback: Init 이미 완료"); return; }

            MDOfflinePlugin.Log?.LogInfo("[MDOffline] Fallback Init 시도");
            try
            {
                var mgr = FindObjectOfType<Dungeon.Mirror.MirrorDungeonManager>();
                if (mgr == null)
                {
                    foreach (var m in FindObjectsOfType<MonoBehaviour>())
                    {
                        if (m.GetType().Name != "MirrorDungeonManager") continue;
                        var mi = m.GetType().GetMethod("Init",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (mi != null) { InvokeInit(m, mi); return; }
                    }
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] Fallback: MirrorDungeonManager 없음");
                    return;
                }
                var initM = typeof(Dungeon.Mirror.MirrorDungeonManager).GetMethod("Init",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (initM == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] Fallback: Init 메서드 없음"); return; }
                InvokeInit(mgr, initM);
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogError($"[MDOffline] Fallback: {ex.Message}"); }

            MDOfflineController.CenterViewportOnNodes();
        }

        internal static void InvokeInit(object mgr, MethodInfo initMethod)
        {
            var ps   = initMethod.GetParameters();
            var args = new object?[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                string tn = ps[i].ParameterType.Name;
                if (tn.Contains("Processor") || tn == "DungeonProcessorBase")
                    args[i] = new MirrorDungeonProcessor();
                else if (tn == "FormerSceneData")
                    args[i] = new FormerSceneData();
                else if (tn == "DelegateEvent")
                {
                    try
                    {
                        System.Action del = () => MDOfflinePlugin.Log?.LogInfo("[MDOffline] afterEvent 콜백");
                        var cm = typeof(Il2CppInterop.Runtime.DelegateSupport)
                            .GetMethod("ConvertDelegate", BindingFlags.Public | BindingFlags.Static)
                            ?.MakeGenericMethod(ps[i].ParameterType);
                        if (cm != null) args[i] = cm.Invoke(null, new object[] { (System.Delegate)del });
                    }
                    catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] DelegateEvent: {ex.Message}"); }
                }
            }
            initMethod.Invoke(mgr, args);
            MDOfflinePlugin.Log?.LogInfo("[MDOffline] Fallback Init 완료!");
            Instance?.ShowStatus("[MDOffline] 미러던전 Init 완료 (fallback)!", 5f);
        }

        // ── PreInitMDSaveData (씬 로드 전 UpdateAll 호출) ───────────────────────
        internal static void PreInitMDSaveData()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmInst   = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdSaveMgr = udmInst?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udmInst);
                if (mdSaveMgr == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] MDSaveDataManager null"); return; }

                var updateAll = mdSaveMgr.GetType().GetMethod("UpdateAll", iF);
                if (updateAll == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] UpdateAll 없음"); return; }

                var ps       = updateAll.GetParameters();
                var saveInfo = Activator.CreateInstance(ps[0].ParameterType);
                ps[0].ParameterType.GetProperty("dungeonId", iF)?.SetValue(saveInfo, 7);
                ps[0].ParameterType.GetProperty("idx",       iF)?.SetValue(saveInfo, 0);

                updateAll.Invoke(mdSaveMgr, new object?[]
                {
                    saveInfo,
                    Activator.CreateInstance(ps[1].ParameterType),
                    Activator.CreateInstance(ps[2].ParameterType)
                });
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] PreInitMDSaveData: UpdateAll 완료 (dungeonId=7)");
            }
            catch (Exception e) { MDOfflinePlugin.Log?.LogError($"[MDOffline] PreInitMDSaveData: {e.Message}"); }
        }

        internal static Type[] GetTypes(System.Reflection.Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                int n = 0;
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) n++;
                var arr = new Type[n]; int j = 0;
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) arr[j++] = ex.Types[i]!;
                return arr;
            }
        }

        internal static Type? FindType(Type[] types, string name)
        {
            foreach (var t in types) if (t?.Name == name) return t;
            return null;
        }

        private void OnGUI()
        {
            if (_statusTtl > 0f && _status.Length > 0)
                GUI.Box(new Rect(10f, 10f, 540f, 28f), _status);
        }

        public void ShowStatus(string msg, float ttl = 5f)
        {
            _status    = msg;
            _statusTtl = ttl;
            MDOfflinePlugin.Log?.LogInfo(msg);
        }
    }

    // ── FormationUIPanel OnConfirm 패치 ──────────────────────────────────────────
    [HarmonyPatch(typeof(MainUI.FormationUIPanel), "OnConfirm")]
    static class Patch_FormationUIPanel_OnConfirm
    {
        static bool Prefix(MainUI.FormationUIPanel __instance)
        {
            // MD 진입 대기 중이거나 전투 노드 선택 대기 중일 때만 처리
            bool isForBattle = MDOfflineController.IsForBattle;
            if (!Patch_OnSelectChapter.IsEnteringMD && !isForBattle) return true;

            try
            {
                // 패널 데이터에서 현재 선택된 Formation 가져오기
                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var panelData = __instance.GetType().GetField("_panelData", bf)?.GetValue(__instance)
                             as MainUI.IFormationPanelData
                             ?? __instance.GetType().GetField("panelData", bf)?.GetValue(__instance)
                             as MainUI.IFormationPanelData;

                // GetCurrentFormation이 내부적으로 MirrorDungeonProgressBridge NRE를 낼 수 있으므로 별도 try-catch
                PlayerUnitFormation? selected = null;
                try
                {
                    var selectedWithUI = panelData?.GetCurrentFormation();
                    selected = selectedWithUI?.Formation;
                }
                catch (Exception gex)
                {
                    MDOfflinePlugin.Log?.LogWarning($"[MDOffline] GetCurrentFormation 크래시 → CachedFormation 폴백: {gex.GetType().Name}");
                    selected = MDOfflinePlugin.CachedFormation;
                }

                if (selected != null)
                {
                    MDOfflinePlugin.CachedFormation = selected;
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 수감자 선택 확정 {selected.PlayerUnits?.Count ?? 0}명");
                }
                else
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] 선택된 편성 없음 → CachedFormation 유지");
                }

                if (isForBattle)
                {
                    MDOfflineController.Instance?.ShowStatus("[MDOffline] 전투 진입 중...", 8f);
                    Patch_UIButton_OnPointerClick.StartBattleDirect(selected);
                }
                else
                {
                    MDOfflineController.Instance?.ShowStatus("[MDOffline] 미러던전 진입 중...", 8f);
                    Patch_OnSelectChapter.TryEnterMD();
                }
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogError($"[MDOffline] Patch_FormationUIPanel_OnConfirm: {ex.Message}");
                if (isForBattle) Patch_UIButton_OnPointerClick.StartBattleDirect(null);
                else             Patch_OnSelectChapter.TryEnterMD();
            }
            return false; // 원본 OnConfirm 차단 (서버 콜 방지)
        }
    }

    // ── FormationUIPanel Close 패치 ───────────────────────────────────────────────
    [HarmonyPatch(typeof(MainUI.FormationUIPanel), "Close")]
    static class Patch_FormationUIPanel_Close
    {
        static void Postfix()
        {
            MDOfflineController.ShowBottomNav();
            if (Patch_OnSelectChapter.IsEnteringMD)
                Patch_OnSelectChapter.CancelEntering();
            MDOfflineController.IsForBattle = false;
        }
    }

    // ── DungeonFormationPanelData_Select.Back() NRE 방지 (레거시, 미사용 시에도 안전하게 유지) ──
    [HarmonyPatch(typeof(Dungeon.DungeonFormationPanelData_Select), "Back")]
    static class Patch_DungeonFormationPanelData_Select_Back
    {
        static bool Prefix() => false;
    }

    // ── StageBattleFormationPanelData.Back() NRE 방지 ────────────────────────────
    // closeEvent=null로 생성했을 때 Back()이 NRE를 발생시키므로 차단
    [HarmonyPatch(typeof(MainUI.StageBattleFormationPanelData), "Back")]
    static class Patch_StageBattleFormationPanelData_Back
    {
        static bool Prefix() => false; // Back() 원본 실행 차단 → Close 패치가 처리
    }

    // ── FormationUIPanel.UpdateCurrentFormation NRE 억제 ─────────────────────────
    // SetDataOpen 내부에서 UpdateCurrentFormation → GetCurrentFormation → GetDungeonData →
    // FormationEgoResourceData.SetData → MirrorDungeonProgressBridge → NRE
    // Finalizer로 예외 억제 → 패널이 정상 열림 (SIN/COST 표시만 비어있음)
    [HarmonyPatch(typeof(MainUI.FormationUIPanel), "UpdateCurrentFormation")]
    static class Patch_FormationUIPanel_UpdateCurrentFormation
    {
        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null)
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] UpdateCurrentFormation NRE 억제: {__exception.GetType().Name}");
            return null; // null 반환 = 예외 억제
        }
    }

    // ── FormationEgoResourceData.SetData NRE 방지 ────────────────────────────────
    // GetCurrentFormation → GetDungeonData → SetData → MirrorDungeonProgressBridge → NRE
    // 이름 기반으로 타입 탐색 (GetType 문자열 조회 실패 방지)
    [HarmonyPatch]
    static class Patch_FormationEgoResourceData_SetData
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                // 여러 방식으로 타입 탐색
                var t = asm.GetType("MainUI.FormationEgoResourceData")
                     ?? asm.GetTypes().FirstOrDefault(x => x.Name == "FormationEgoResourceData");
                if (t == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] FormationEgoResourceData 타입 없음"); return null; }
                var m = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                         .FirstOrDefault(x => x.Name == "SetData");
                if (m != null) MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Patching {t.FullName}.SetData OK");
                else           MDOfflinePlugin.Log?.LogWarning($"[MDOffline] {t.FullName} SetData 메서드 없음");
                return m;
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogError($"[MDOffline] FormationEgoResourceData TargetMethod: {ex.Message}"); return null; }
        }

        static bool Prefix() => false; // EGO 리소스 계산 스킵 — MD 모의 데이터에 필요한 유닛 모델 없음
    }

    // ── OnSelectChapter 패치 ─────────────────────────────────────────────────────
    [HarmonyPatch]
    static class Patch_OnSelectChapter
    {
        private static bool _entering = false;
        internal static bool IsEnteringMD => _entering;

        static MethodBase? TargetMethod()
        {
            try
            {
                var asm   = typeof(Server.HttpApiRequester).Assembly;
                var t     = asm.GetType("MainUI.SubChapterScrollView");
                if (t == null) { MDOfflinePlugin.Log?.LogError("[MDOffline] SubChapterScrollView 없음"); return null; }
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                foreach (var m in t.GetMethods(flags))
                    if (m.Name == "OnSelectChapter") { MDOfflinePlugin.Log?.LogInfo("[MDOffline] Patching OnSelectChapter"); return m; }
                foreach (var m in t.GetMethods(flags))
                    if (m.Name == "OnSelect") { MDOfflinePlugin.Log?.LogInfo("[MDOffline] Patching OnSelect (fallback)"); return m; }
                return null;
            }
            catch (Exception e) { MDOfflinePlugin.Log?.LogError($"[MDOffline] TargetMethod: {e.Message}"); return null; }
        }

        static bool Prefix(object[] __args)
        {
            try
            {
                if (_entering) return false;
                if (SceneManager.GetActiveScene().name == "StoryDungeon") return true;
                if (__args == null || __args.Length == 0 || __args[0] == null) return true;

                int mapAreaId = GetMapAreaId(__args[0]);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] OnSelectChapter — mapAreaId={mapAreaId}");
                if (mapAreaId != 103) return true;

                MDOfflinePlugin.Log?.LogInfo("[MDOffline] mapAreaId==103 → 편성 선택 후 MirrorDungeonScene 진입");
                _entering = true;
                MDOfflineController.Instance?.ShowNativeFormationPanel(forBattle: false);
                return false;
            }
            catch (Exception e) { MDOfflinePlugin.Log?.LogError($"[MDOffline] Prefix: {e.Message}"); _entering = false; return true; }
        }

        // SendEnterStoryDungeon 를 사용하지 않고 씬 직접 로드
        internal static void CancelEntering() { _entering = false; }

        // → UserStoryDungeonSaveData 오염 방지 (InitUnitDictionary Key 중복 버그 근본 해결)
        internal static bool TryEnterMD()
        {
            try
            {
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] TryEnterMD: PreInitMDSaveData → MirrorDungeonScene 직접 로드");
                MDOfflineController.PreInitMDSaveData();
                SceneManager.LoadScene("MirrorDungeonScene");
                _entering = false;
                return true;
            }
            catch (Exception e)
            {
                MDOfflinePlugin.Log?.LogError($"[MDOffline] TryEnterMD: {(e.InnerException ?? e).Message}");
                _entering = false;
                return false;
            }
        }

        static unsafe int GetMapAreaId(object item)
        {
            object? data = null;
            try { data = item.GetType().GetProperty("Data", BindingFlags.Public | BindingFlags.Instance)?.GetValue(item); } catch { }
            if (data == null) return 0;

            IntPtr ptr = IntPtr.Zero;
            try { ptr = (IntPtr)data.GetType().GetProperty("Pointer", BindingFlags.Public | BindingFlags.Instance)!.GetValue(data)!; } catch { }
            if (ptr == IntPtr.Zero) return 0;

            IntPtr buf = Marshal.AllocHGlobal(8);
            try
            {
                IntPtr cls = IL2CPP.il2cpp_object_get_class(ptr);
                while (cls != IntPtr.Zero)
                {
                    IntPtr field = IL2CPP.il2cpp_class_get_field_from_name(cls, "_mapAreaId");
                    if (field != IntPtr.Zero)
                    {
                        IL2CPP.il2cpp_field_get_value(ptr, field, (void*)buf);
                        return Marshal.ReadInt32(buf);
                    }
                    cls = IL2CPP.il2cpp_class_get_parent(cls);
                }
            }
            catch (Exception e) { MDOfflinePlugin.Log?.LogError($"[MDOffline] GetMapAreaId: {e.Message}"); }
            finally { Marshal.FreeHGlobal(buf); }
            return 0;
        }

    }

    // ── MirrorDungeonManager.Init 패치 ───────────────────────────────────────────
    [HarmonyPatch(typeof(Dungeon.Mirror.MirrorDungeonManager), "Init")]
    static class Patch_MirrorDungeonManager_Init
    {
        static void Prefix(ref DungeonProcessorBase processor, ref FormerSceneData formerSceneData)
        {
            try
            {
                MDOfflineController.InitCalled = true;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Init Prefix — processor={processor?.GetType().Name ?? "null"}");
                if (processor == null)
                {
                    processor = new MirrorDungeonProcessor();
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] MirrorDungeonProcessor 주입");
                }
                if (formerSceneData == null)
                {
                    formerSceneData = new FormerSceneData();
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] FormerSceneData 주입");
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogError($"[MDOffline] Init Prefix: {ex.Message}"); }
        }

        static void Postfix(Dungeon.Mirror.MirrorDungeonManager __instance)
        {
            MDOfflinePlugin.Log?.LogInfo("[MDOffline] Init Postfix 시작");

            // 1. 검정 오버레이 제거
            try { __instance.SetBlackIamgeActive(false); MDOfflinePlugin.Log?.LogInfo("[MDOffline] SetBlackIamgeActive(false) OK"); }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetBlackIamgeActive: {ex.Message}"); }

            // 2. 테마 1517 선택
            try { __instance.ConfirmSelectTheme(0, 1517); MDOfflinePlugin.Log?.LogInfo("[MDOffline] ConfirmSelectTheme(0,1517) OK"); }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] ConfirmSelectTheme: {ex.Message}"); }

            // 3. currentInfo._dungeonId = 1517
            //    v0.3.5 버그: GetField("_dungeonId") → null (field 아님)
            //    v0.4.0 수정: GetProperty("_dungeonId") 사용 (REPL에서 확인)
            SetDungeonId1517();

            // 4. ThemeInfo 주입: currentInfo._themeInfos에 RandomDungeonMapThemeFormat(tfid=1517) 추가
            //    v0.4.0 버그: ConfirmSelectTheme 서버응답이 없어 _themeInfos=empty
            //    → GetCurrentThemeStaticData()=null → SetData()에서 스프라이트 null/투명
            //    v0.4.1 수정: 직접 주입으로 GetCurrentThemeStaticData() 정상 반환
            InjectThemeInfo();

            // 5. 노드 7개 주입 (비어있던 dungeonMap.nodes에 추가)
            InjectNodes();

            // 5.5 PassingNodeIds = [1]: START(nid=0)에서 이동 가능한 노드 명시
            //     SetMap 이전에 주입해야 NodeUI.Init이 nid=1을 accessible 상태로 초기화함
            InjectPassingNodeIds(new[] { 1 });

            // 6. 뷰포트 스트레치를 SetMap 전에 수행 — 올바른 viewport 크기로 SetMap이 스크롤 위치 계산
            MDOfflineController.SetupFloorScrollRect();

            // 7. 맵 데이터 로드 (InjectThemeInfo 후라 GetCurrentThemeStaticData() 정상)
            try { __instance.SetData(); MDOfflinePlugin.Log?.LogInfo("[MDOffline] SetData() OK"); }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetData: {ex.Message}"); }

            // SetMap 전: UnusedNodes 풀 보충 (2개뿐이라 5개가 빈 오브젝트가 됐던 문제)
            MDOfflineController.PrePopulateNodePool();

            // SetMap(0)이 PlayerToken 위치로 content.anchoredPosition을 자연스럽게 설정 — 건드리지 않음
            try { __instance.SetMap(0); MDOfflinePlugin.Log?.LogInfo("[MDOffline] SetMap(0) OK"); }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetMap: {ex.Message}"); }

            // 8. UI 정리 즉시 1회
            MDOfflineController.DisableUIBlockers();
            MDOfflineController.HideUIFrontCanvas();
            MDOfflineController.LogMapHierarchy();
            MDOfflineController.CenterViewportOnNodes();

            SetCostMax();

            MDOfflineController.Instance?.ShowStatus("[MDOffline] v0.7.9 Init 완료!", 5f);
        }

        internal static void SetCostMax()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var udm = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mgr = udm?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udm);
                var run = mgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mgr);
                var ci  = run?.GetType().GetProperty("currentInfo", iF)?.GetValue(run);
                if (ci == null) return;
                var p = ci.GetType().GetProperty("Cost", iF);
                if (p?.CanWrite == true) p.SetValue(ci, 9999);
                else ci.GetType().GetProperty("_Cost_k__BackingField", iF)?.SetValue(ci, 9999);
                // Cost 설정 완료 (로그 생략)
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetCostMax: {ex.Message}"); }
        }

        // _dungeonId는 field가 아닌 property (REPL GetField=null, GetProperty=성공 확인)
        private static void SetDungeonId1517()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmInst    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdSaveMgr  = udmInst?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udmInst);
                var curRunning = mdSaveMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdSaveMgr);
                var ci         = curRunning?.GetType().GetProperty("currentInfo", iF)?.GetValue(curRunning);

                if (ci == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] SetDungeonId: currentInfo null"); return; }

                var prop = ci.GetType().GetProperty("_dungeonId",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(ci, 1517);
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] currentInfo._dungeonId = {prop.GetValue(ci)}");
                }
                else
                {
                    MDOfflinePlugin.Log?.LogWarning($"[MDOffline] _dungeonId prop={prop?.Name ?? "null"} canWrite={prop?.CanWrite}");
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetDungeonId: {ex.Message}"); }
        }

        // currentInfo._themeInfos에 RandomDungeonMapThemeFormat(tfid=1517) 주입
        // → GetCurrentThemeId()=1517, GetCurrentThemeStaticData() 비null → 스프라이트 정상 렌더
        private static void InjectThemeInfo()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmInst    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdSaveMgr  = udmInst?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udmInst);
                var curRunning = mdSaveMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdSaveMgr);
                var ci         = curRunning?.GetType().GetProperty("currentInfo", iF)?.GetValue(curRunning);
                if (ci == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectThemeInfo: currentInfo null"); return; }

                var tfmt  = new Server.RandomDungeonMapThemeFormat();
                tfmt.tfid = 1517;
                tfmt.tid  = 1517;
                tfmt.f    = 0;
                tfmt.idx  = 0;
                tfmt.egs  = new Il2CppSystem.Collections.Generic.List<int>();
                tfmt.upegs = new Il2CppSystem.Collections.Generic.List<int>();

                var themeInfos = ci.GetType().GetProperty("_themeInfos", iF)?.GetValue(ci)
                    as Il2CppSystem.Collections.Generic.List<Server.RandomDungeonMapThemeFormat>;
                if (themeInfos != null)
                {
                    themeInfos.Clear();
                    themeInfos.Add(tfmt);
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] ThemeInfo 주입: tfid=1517 count={themeInfos.Count}");
                }
                else
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectThemeInfo: _themeInfos 캐스트 실패");
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] InjectThemeInfo: {ex.Message}"); }
        }

        // START(s=0) → SHOP(s=1) → BOSS(s=2) 3노드 구조
        // e: 0=START, 10=SHOP, 6=BOSS
        private static void InjectNodes()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmInst    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdSaveMgr  = udmInst?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udmInst);
                var curRunning = mdSaveMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdSaveMgr);
                var dungeonMap = curRunning?.GetType().GetProperty("dungeonMap", iF)?.GetValue(curRunning);
                var nodes      = dungeonMap?.GetType().GetProperty("nodes", iF)?.GetValue(dungeonMap);

                if (nodes == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectNodes: nodes null"); return; }

                nodes.GetType().GetMethod("Clear")?.Invoke(nodes, null);
                var addM = nodes.GetType().GetMethod("Add");
                if (addM == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] nodes.Add 없음"); return; }

                addM.Invoke(nodes, new object[] { MakeNode(0, 0, 0, 0,  0,       new[]{1}) });        // START
                addM.Invoke(nodes, new object[] { MakeNode(0, 1, 1, 10, 0,       new[]{2}) });        // SHOP
                addM.Invoke(nodes, new object[] { MakeNode(0, 2, 2, 6,  9000003, new int[0]) });      // BOSS

                var cnt = nodes.GetType().GetProperty("Count")?.GetValue(nodes);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] 노드 {cnt}개 주입 완료 (START→SHOP→BOSS)");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogError($"[MDOffline] InjectNodes: {ex.Message}\n{ex.StackTrace}");
            }
        }

        // currentInfo.Passingnodeids = 지정 nodeId 목록
        // SetMap 전에 호출해야 NodeUI.Init이 accessible 상태로 프레임을 활성화함
        internal static void InjectPassingNodeIds(int[] ids)
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmInst    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdSaveMgr  = udmInst?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udmInst);
                var curRunning = mdSaveMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdSaveMgr);
                var ci         = curRunning?.GetType().GetProperty("currentInfo", iF)?.GetValue(curRunning);
                if (ci == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectPassingNodeIds: currentInfo null"); return; }

                var pnids = ci.GetType().GetProperty("Passingnodeids", iF)?.GetValue(ci);
                pnids?.GetType().GetMethod("Clear")?.Invoke(pnids, null);
                var addM = pnids?.GetType().GetMethod("Add");
                foreach (var id in ids) addM?.Invoke(pnids, new object[] { id });

                var cnt = pnids?.GetType().GetProperty("Count")?.GetValue(pnids);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Passingnodeids → [{string.Join(",", ids)}] count={cnt}");
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] InjectPassingNodeIds: {ex.Message}"); }
        }

        // Server.RandomDungeonMapNodeFormatForMapFormat 직접 생성 (REPL 확인)
        // MirrorDungeonMapNodeInfo 생성자에 format 객체 전달
        private static MirrorDungeonMapNodeInfo MakeNode(int f, int s, int nid, int e, int eid, int[] nextNids)
        {
            var fmt = new Server.RandomDungeonMapNodeFormatForMapFormat();
            fmt.f   = f;
            fmt.s   = s;
            fmt.nid = nid;
            fmt.e   = e;
            fmt.eid = eid;
            fmt.nnids = new Il2CppSystem.Collections.Generic.List<int>();
            foreach (var id in nextNids) fmt.nnids.Add(id);
            return new MirrorDungeonMapNodeInfo(fmt);
        }
    }

    // ── GetShopInfo 패치: EGO 기프트/회복/편성 데이터 주입 ─────────────────────────
    [HarmonyPatch]
    static class Patch_GetShopInfo
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIControllerModel");
                return t?.GetMethod("GetShopInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static bool Prefix(ref object __result)
        {
            try
            {
                var asm   = typeof(Server.HttpApiRequester).Assembly;
                var bf    = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var types = MDOfflineController.GetTypes(asm);

                var shopStaticType = MDOfflineController.FindType(types, "MirrorDungeonShopStaticData");
                if (shopStaticType == null) return true;

                var shopStatic = Activator.CreateInstance(shopStaticType);

                // EGO 기프트 슬롯
                var egoGiftSdType = MDOfflineController.FindType(types, "DungeonShopEgoGiftStaticData");
                var egoGiftProp   = shopStaticType.GetProperty("egoGift", bf);
                if (egoGiftSdType != null && egoGiftProp != null)
                {
                    int[] egoIds = { 9003, 9009, 9034, 9053, 9071, 9023, 9027, 9041 };
                    var list = Activator.CreateInstance(egoGiftProp.PropertyType);
                    var addM = egoGiftProp.PropertyType.GetMethod("Add");
                    foreach (var eid in egoIds)
                    {
                        var item = Activator.CreateInstance(egoGiftSdType);
                        egoGiftSdType.GetProperty("id",    bf)?.SetValue(item, eid);
                        egoGiftSdType.GetProperty("price", bf)?.SetValue(item, 200);
                        addM?.Invoke(list, new[] { item });
                    }
                    egoGiftProp.SetValue(shopStatic, list);
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] GetShopInfo: egoGift {egoIds.Length}개 주입");
                }

                // 회복 슬롯 (개인 HP 회복 1개)
                var healSdType = MDOfflineController.FindType(types, "DungeonShopHealStaticData");
                var healProp   = shopStaticType.GetProperty("heal", bf);
                if (healSdType != null && healProp != null)
                {
                    var list = Activator.CreateInstance(healProp.PropertyType);
                    var addM = healProp.PropertyType.GetMethod("Add");
                    var h = Activator.CreateInstance(healSdType);
                    healSdType.GetProperty("index",              bf)?.SetValue(h, 0);
                    healSdType.GetProperty("price",              bf)?.SetValue(h, 50);
                    healSdType.GetProperty("isForAll",           bf)?.SetValue(h, false);
                    healSdType.GetProperty("isRevive",           bf)?.SetValue(h, false);
                    healSdType.GetProperty("isHealHpPercentage", bf)?.SetValue(h, false);
                    healSdType.GetProperty("healHpAmount",       bf)?.SetValue(h, 20f);
                    healSdType.GetProperty("isHealMpPercentage", bf)?.SetValue(h, false);
                    healSdType.GetProperty("healMpAmount",       bf)?.SetValue(h, 0f);
                    addM?.Invoke(list, new[] { h });
                    healProp.SetValue(shopStatic, list);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] GetShopInfo: heal 슬롯 주입");
                }

                // 편성 변경 아이템 (빈 인스턴스)
                var cfType = MDOfflineController.FindType(types, "DungeonShopChangeFormationItem");
                var cfProp = shopStaticType.GetProperty("changeFormation", bf);
                if (cfType != null && cfProp != null)
                    cfProp.SetValue(shopStatic, Activator.CreateInstance(cfType));

                __result = shopStatic;
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] GetShopInfo mock 완료");
                return false;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] GetShopInfo Prefix: {ex.Message}");
                return true;
            }
        }
    }

    // MirrorDungeonShopItemSlot.Initilize 패치:
    // showEgoGiftPopupEvent를 "즉시 기프트 추가 + confirmEvent.Invoke()" 액션으로 교체
    // → 팝업 없이 클릭 즉시 메모리에 EGO 기프트 추가
    [HarmonyPatch]
    static class Patch_ShopItemSlot_Initilize
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                Type slotT = null;
                foreach (var t in asm.GetTypes())
                    if (t.Name == "MirrorDungeonShopItemSlot") { slotT = t; break; }
                return slotT?.GetMethod("Initilize",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        // 런 단위 구매 추적 (중복 방지용)
        private static readonly System.Collections.Generic.HashSet<int> _purchased = new();
        internal static void ResetPurchased() => _purchased.Clear();

        // EgoGiftInjector._allGifts 에서 추출한 전체 EGO 기프트 ID 목록 (외부 패치에서도 접근)
        internal static readonly int[] _allGiftIds = {
            1001,1002,1003,1004,1006,1011,1012,1013,1014,1015,1016,1018,1024,1032,1033,
            1037,1038,1039,1040,1041,1042,1043,1044,1046,1048,1049,1050,
            9001,9002,9003,9004,9005,9006,9007,9008,9009,9010,9011,9012,9013,9014,9015,
            9016,9017,9018,9019,9020,9021,9022,9023,9024,9025,9026,9027,9028,9029,9030,
            9031,9032,9033,9034,9035,9036,9037,9038,9039,9040,9041,9042,9043,9044,9045,
            9046,9047,9048,9049,9050,9051,9052,9053,9054,9055,9056,9057,9058,9059,9060,
            9061,9062,9063,9064,9065,9066,9067,9068,9069,9070,9071,9072,9073,9074,9075,
            9076,9077,9078,9079,9080,9081,9082,9083,9084,9085,9086,9087,9088,9089,9090,
            9091,9092,9093,9094,9095,9096,9097,9098,9099,9100,9101,9102,9103,9104,9105,
            9106,9107,9108,9109,9110,9111,9112,9113,9114,9115,9116,9117,9118,9119,9120,
            9121,9122,9123,9124,9125,9126,9127,9128,9129,9130,9131,9132,9133,9134,9135,
            9136,9137,9138,9139,9140,9141,9142,9143,9144,9145,9146,9147,9148,9149,9150,
            9151,9152,9153,9154,9155,9156,9157,9158,9159,9160,9161,9162,9163,9164,9165,
            9166,9167,9168,9169,9170,9171,9172,9173,9174,9175,9176,9177,9178,9179,9180,
            9181,9182,9183,9184,9185,9186,9187,9188,9189,9190,9191,9192,9193,9194,9195,
            9196,9197,9198,9199,9200,9201,9202,9203,9204,9205,9206,9207,9208,9209,9210,
            9211,9212,9213,9214,9215,9216,9217,9218,9219,9220,9221,9222,9223,9224,9225,
            9226,9228,9230,9232,9233,9234,9235,9236,9237,9238,9239,9240,9241,9242,9243,
            9244,9245,9246,9248,9249,9256,9257,9258,9259,9260,9261,9262,9263,9264,9265,
            9266,9267,9268,
            9403,9404,9407,9408,9409,9410,9413,9414,9415,9416,9419,9420,9423,9424,9427,
            9428,9429,9430,9431,9432,9433,9434,9435,9436,9437,9438,9439,9440,
            9701,9702,9703,9704,9705,9706,9707,9708,9709,9710,9711,9712,9713,9714,9715,
            9716,9717,9718,9719,9720,9721,9722,9723,9724,9725,9726,9727,9728,9729,9730,
            9731,9732,9733,9734,9735,9736,9737,9738,9739,9740,9741,9742,9743,9744,9745,
            9746,9747,9748,9749,9750,9751,9752,9753,9754,9755,9756,9757,9758,9759,9760,
            9761,9762,9763,9764,9765,9766,9767,9768,9769,9770,9771,9772,9773,9774,9775,
            9776,9777,9778,9779,9780,9781,9782,9783,9784,9785,9786,9787,9788,9789,9790,
            9791,9792,9793,9794,9795,9796,9797,9798,9800,9801,9802,9803,9804,9805,9806,
            9807,9808,9809,9810,9811,9812,9813,9814,9816,9817,9819,9820,9821,9822,9823,
            9824,9825,9826,9827,9828,9829,9830,9831,9832,9833,9834,9835,9836,9837,9838,
            9839,9840,9841,9842,9843,
        };

        // 상점 진입 시 전체 EGO 기프트 일괄 주입 (currentInfo 접근 1회로 최적화)
        internal static void InjectAllEgoGifts()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static  | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var aF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                var udm    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdMgr  = udm?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udm);
                var curRun = mdMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdMgr);
                var ci     = curRun?.GetType().GetProperty("currentInfo", iF)?.GetValue(curRun);
                if (ci == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectAllEgoGifts: ci null"); return; }

                var egsProp = ci.GetType().GetProperty("_egoGifts", iF)
                           ?? ci.GetType().GetProperty("egs", iF)
                           ?? ci.GetType().GetProperty("EgoGifts", iF);
                if (egsProp == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectAllEgoGifts: _egoGifts 없음"); return; }

                var egs = egsProp.GetValue(ci);
                if (egs == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectAllEgoGifts: egs null"); return; }

                var addM     = egs.GetType().GetMethod("Add");
                var countP   = egs.GetType().GetProperty("Count");
                if (addM == null) return;

                var itemType = addM.GetParameters()[0].ParameterType;

                // 생성자 + 포맷 파라미터 인덱스를 한 번 탐색
                ConstructorInfo?  bestCtor     = null;
                ParameterInfo[]?  bestPs       = null;
                int               fmtIdx       = -1;
                foreach (var ctor in itemType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    var ps = ctor.GetParameters();
                    for (int j = 0; j < ps.Length; j++)
                    {
                        string tn = ps[j].ParameterType.Name;
                        if (tn.Contains("EgoGiftFormat") || (tn.Contains("EgoGift") && tn.Contains("Format")))
                        {
                            bestCtor = ctor; bestPs = ps; fmtIdx = j; break;
                        }
                    }
                    if (bestCtor != null) break;
                    if (bestCtor == null) { bestCtor = ctor; bestPs = ps; }
                }
                if (bestCtor == null || bestPs == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] InjectAllEgoGifts: 생성자 없음"); return; }

                Type? fmtType = fmtIdx >= 0 ? bestPs[fmtIdx].ParameterType : null;
                FieldInfo?  fmtIdFld   = fmtType?.GetField("id", aF);
                FieldInfo?  fmtPidsFld = fmtType?.GetField("pids", aF);

                int added = 0;
                foreach (var giftId in _allGiftIds)
                {
                    if (!_purchased.Add(giftId)) continue;

                    var args = new object?[bestPs.Length];
                    for (int j = 0; j < bestPs.Length; j++)
                    {
                        if (j == fmtIdx && fmtType != null)
                        {
                            try
                            {
                                var fmt = Activator.CreateInstance(fmtType);
                                if (fmt != null)
                                {
                                    fmtIdFld?.SetValue(fmt, giftId);
                                    if (fmtPidsFld != null)
                                        try { fmtPidsFld.SetValue(fmt, Activator.CreateInstance(fmtPidsFld.FieldType)); } catch { }
                                }
                                args[j] = fmt;
                            }
                            catch { args[j] = null; }
                        }
                        else if (bestPs[j].ParameterType == typeof(int))  args[j] = 0;
                        else if (bestPs[j].ParameterType == typeof(bool)) args[j] = false;
                        else
                        {
                            try { args[j] = Activator.CreateInstance(bestPs[j].ParameterType); } catch { args[j] = null; }
                        }
                    }
                    try { addM.Invoke(egs, new[] { bestCtor.Invoke(args) }); added++; }
                    catch { }
                }

                MDOfflinePlugin.CachedEgoGiftList = egs;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] InjectAllEgoGifts 완료: {added}개 추가 (총 {(int)(countP?.GetValue(egs) ?? 0)}개 보유, 캐시 저장)");
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] InjectAllEgoGifts: {ex.Message}"); }
        }

        static bool Prefix(ref Il2CppSystem.Action<int, DelegateEvent> showEgoGiftPopupEvent)
        {
            System.Action<int, DelegateEvent> managed = (egoGiftId, confirmEvent) =>
            {
                bool opened = TryOpenFullGiftPanel(confirmEvent);
                if (!opened)
                {
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] Fallback AutoBuy EgoGift {egoGiftId}");
                    TryInjectEgoGift(egoGiftId);
                    try { confirmEvent?.Invoke(); }
                    catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] confirmEvent: {ex.Message}"); }
                    Patch_MirrorDungeonManager_Init.SetCostMax();
                }
            };
            showEgoGiftPopupEvent = Il2CppInterop.Runtime.DelegateSupport
                .ConvertDelegate<Il2CppSystem.Action<int, DelegateEvent>>(managed);
            return true;
        }

        static bool TryOpenFullGiftPanel(DelegateEvent confirmEvent)
        {
            try
            {
                var bf      = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var allObjs = UnityEngine.Resources.FindObjectsOfTypeAll<MonoBehaviour>();

                var idList = new Il2CppSystem.Collections.Generic.List<int>();
                foreach (var id in _allGiftIds) idList.Add(id);

                foreach (var mb in allObjs)
                {
                    MethodInfo? target = null;
                    foreach (var m in mb.GetType().GetMethods(bf))
                    {
                        if (m.Name != "ShowEgoGiftPopup") continue;
                        var ps = m.GetParameters();
                        if (ps.Length < 2) continue;
                        if (!ps[0].ParameterType.Name.Contains("List")) continue;
                        if (ps[1].ParameterType.Name != "DelegateEvent") continue;
                        target = m;
                        break;
                    }
                    if (target == null) continue;

                    target.Invoke(mb, new object[] { idList, confirmEvent });
                    MDOfflinePlugin.Log?.LogInfo($"[MDOffline] ShowEgoGiftPopup(IList {idList.Count}개) 호출: {mb.GetType().Name}");
                    return true;
                }

                MDOfflinePlugin.Log?.LogWarning("[MDOffline] ShowEgoGiftPopup(IList) 대상 MonoBehaviour 없음");
                return false;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TryOpenFullGiftPanel: {ex.Message}");
                return false;
            }
        }

        internal static void TryInjectEgoGift(int egoGiftId)
        {
            // HashSet 기반 중복 방지
            if (!_purchased.Add(egoGiftId))
            {
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] EgoGift {egoGiftId} 이미 구매 — 스킵");
                return;
            }

            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static  | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
                var aF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                var udm    = asm.GetType("UserDataManager")?.GetProperty("Instance", sf)?.GetValue(null);
                var mdMgr  = udm?.GetType().GetProperty("MirrorDungeonSaveDataManager", iF)?.GetValue(udm);
                var curRun = mdMgr?.GetType().GetProperty("CurrentRunning", iF)?.GetValue(mdMgr);
                var ci     = curRun?.GetType().GetProperty("currentInfo", iF)?.GetValue(curRun);
                if (ci == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryInjectEgoGift: ci null"); return; }

                var egsProp = ci.GetType().GetProperty("_egoGifts", iF)
                           ?? ci.GetType().GetProperty("egs", iF)
                           ?? ci.GetType().GetProperty("EgoGifts", iF);
                if (egsProp == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryInjectEgoGift: _egoGifts 없음"); return; }

                var egs = egsProp.GetValue(ci);
                if (egs == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryInjectEgoGift: egs null"); return; }

                var addM     = egs.GetType().GetMethod("Add");
                if (addM == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryInjectEgoGift: Add 없음"); return; }

                var itemType  = addM.GetParameters()[0].ParameterType;
                var countProp = egs.GetType().GetProperty("Count");

                // DungeonMapEgoGift(DungeonMapEgoGiftFormat fmt, int ul) 형태이므로
                // fmt.id = egoGiftId 를 설정해야 스프라이트가 올바르게 로드됨
                object? item = null;
                var ctors = itemType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var ctor in ctors)
                {
                    var ps   = ctor.GetParameters();
                    var args = new object?[ps.Length];
                    bool ok  = true;
                    for (int j = 0; j < ps.Length; j++)
                    {
                        string tn = ps[j].ParameterType.Name;
                        if (tn.Contains("EgoGiftFormat") || tn.Contains("EgoGift") && tn.Contains("Format"))
                        {
                            // 포맷 타입 — id 필드를 egoGiftId 로 설정
                            try
                            {
                                var fmt = Activator.CreateInstance(ps[j].ParameterType);
                                if (fmt == null) { ok = false; break; }
                                // id 설정 (field 우선, 없으면 property)
                                var idFld = ps[j].ParameterType.GetField("id", aF);
                                if (idFld != null) idFld.SetValue(fmt, egoGiftId);
                                else ps[j].ParameterType.GetProperty("id", iF)?.SetValue(fmt, egoGiftId);
                                // pids 빈 리스트
                                var pidsFld = ps[j].ParameterType.GetField("pids", aF);
                                if (pidsFld != null)
                                    try { pidsFld.SetValue(fmt, Activator.CreateInstance(pidsFld.FieldType)); } catch { }
                                args[j] = fmt;
                            }
                            catch { ok = false; break; }
                        }
                        else if (tn == "Int32")   args[j] = 0;
                        else if (tn == "Boolean")  args[j] = false;
                        else
                        {
                            try { args[j] = Activator.CreateInstance(ps[j].ParameterType); }
                            catch { args[j] = null; }
                        }
                    }
                    if (!ok) continue;
                    try
                    {
                        item = ctor.Invoke(args);
                        break;
                    }
                    catch (Exception ex2)
                    {
                        MDOfflinePlugin.Log?.LogWarning($"[MDOffline] ctor 실패: {(ex2.InnerException ?? ex2).Message}");
                    }
                }

                if (item == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] DungeonMapEgoGift 생성 실패"); return; }

                addM.Invoke(egs, new[] { item });
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] EgoGift {egoGiftId} → _egoGifts 추가 성공 (총 {(int)(countProp?.GetValue(egs) ?? 0)}개)");

                // DungeonProgressManager 내부 캐시를 save data와 동기화
                try
                {
                    var dpmType = asm.GetType("Dungeon.DungeonProgressManager");
                    var setM    = dpmType?.GetMethod("SetAcquiredEgoGiftList", aF);
                    if (setM != null)
                    {
                        setM.Invoke(null, new[] { egs });
                        MDOfflinePlugin.Log?.LogInfo("[MDOffline] DPM.SetAcquiredEgoGiftList 동기화 완료");
                    }
                    else
                        MDOfflinePlugin.Log?.LogWarning("[MDOffline] SetAcquiredEgoGiftList 메서드 없음");
                }
                catch (Exception ex2) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] SetAcquiredEgoGiftList: {ex2.Message}"); }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TryInjectEgoGift: {ex.Message}"); }
        }
    }

    // IsClickable → true 강제: 코스트 부족 표시 제거 + 클릭 활성화
    [HarmonyPatch]
    static class Patch_IsClickable
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var types = MDOfflineController.GetTypes(typeof(Server.HttpApiRequester).Assembly);
                var baseT = MDOfflineController.FindType(types, "DungeonShopProductBase");
                return baseT?.GetMethod("get_IsClickable",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static bool Prefix(ref bool __result) { __result = true; return false; }
    }

    // GetCost → 9999 강제: UI 코스트 표시 및 구매 가능 판단 모두 적용
    [HarmonyPatch]
    static class Patch_GetCost
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly
                    .GetType("Dungeon.Shop.MirrorDungeonShopUIControllerModel");
                return t?.GetMethod("GetCost",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static bool Prefix(ref int __result) { __result = 9999; return false; }
    }

    // GetBuffInfo: DungeonStartBuffShopData null → DungeonShopProduct_ChangeFormation NRE 방지
    [HarmonyPatch]
    static class Patch_GetBuffInfo
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIControllerModel");
                return t?.GetMethod("GetBuffInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static bool Prefix(ref object __result)
        {
            try
            {
                var asm   = typeof(Server.HttpApiRequester).Assembly;
                var types = MDOfflineController.GetTypes(asm);
                var buffType = MDOfflineController.FindType(types, "DungeonStartBuffShopData");
                if (buffType != null)
                {
                    __result = Activator.CreateInstance(buffType);
                    MDOfflinePlugin.Log?.LogInfo("[MDOffline] GetBuffInfo mock 반환");
                    return false;
                }
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] GetBuffInfo Prefix: {ex.Message}"); }
            return true;
        }
    }

    // ── GetProductSlotFormats mock: EGO 기프트/회복/편성 슬롯 포맷 주입 ────────────
    // DUNGEON_SHOP_PRODUCT_TYPES: HEAL=1, EGO_GIFT=3, CHANGE_FORMATION=4
    // CreateShopProductDataList(formats, shopStaticData, startBuffData, isStart) 에서 t 값으로 분기
    [HarmonyPatch]
    static class Patch_GetProductSlotFormats
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIControllerModel");
                return t?.GetMethod("GetProductSlotFormats",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static bool Prefix(ref object __result)
        {
            try
            {
                var list = new Il2CppSystem.Collections.Generic.List<Server.UserMirrorDungeonShopSlotFormat_NEW>();

                foreach (var id in Patch_ShopItemSlot_Initilize._allGiftIds)
                {
                    var s = new Server.UserMirrorDungeonShopSlotFormat_NEW();
                    s.t = "3"; s.id = id; s.s = 0;
                    list.Add(s);
                }

                var heal = new Server.UserMirrorDungeonShopSlotFormat_NEW();
                heal.t = "1"; heal.id = 0; heal.s = 0;
                list.Add(heal);

                var cf = new Server.UserMirrorDungeonShopSlotFormat_NEW();
                cf.t = "4"; cf.id = 0; cf.s = 0;
                list.Add(cf);

                __result = list;
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] GetProductSlotFormats: {list.Count}개 (EGO×{Patch_ShopItemSlot_Initilize._allGiftIds.Length}+HEAL+CF)");
                return false;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] GetProductSlotFormats Prefix: {ex.Message}");
                return true;
            }
        }
    }

    // EgoGiftListPopup.Open() → SetDataOpen(currentInfo._egoGifts, ...) 으로 교체
    // Open()은 데이터 없이 팝업만 띄움 → "보유 E.G.O 기프트 없음" 표시됨
    // 실제 보유 목록(currentInfo._egoGifts = List<DungeonMapEgoGift>)을 직접 주입
    [HarmonyPatch(typeof(MainUI.EgoGiftListPopup), "Open")]
    static class Patch_EgoGiftListPopup_Open
    {
        private static bool _inSetDataOpen = false;

        static bool Prefix(MainUI.EgoGiftListPopup __instance)
        {
            if (_inSetDataOpen) return true;

            var egs = MDOfflinePlugin.CachedEgoGiftList;
            if (egs == null)
            {
                MDOfflinePlugin.Log?.LogWarning("[MDOffline] EgoGiftListPopup.Open: CachedEgoGiftList null → 원본 실행");
                return true;
            }

            try
            {
                var setDataOpen = typeof(MainUI.EgoGiftListPopup)
                    .GetMethod("SetDataOpen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (setDataOpen == null) return true;

                _inSetDataOpen = true;
                try { setDataOpen.Invoke(__instance, new object?[] { egs, null, null, false, null }); }
                finally { _inSetDataOpen = false; }

                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] EgoGiftListPopup.SetDataOpen(캐시) 호출");
                return false;
            }
            catch (Exception ex)
            {
                _inSetDataOpen = false;
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Patch_EgoGiftListPopup_Open: {ex.Message}");
                return true;
            }
        }
    }

    // GetUserShopInfo: UserDungeonShopData 파라미터 없는 생성자 없음 → null 반환 허용
    [HarmonyPatch]
    static class Patch_GetUserShopInfo
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIControllerModel");
                return t?.GetMethod("GetUserShopInfo",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null)
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] GetUserShopInfo NRE 억제");
            return null;
        }
    }

    // CreateShopProductDataList 완전 mock: EgoGiftListPopup null로 인한 0개 문제 우회
    // Initialize(null,...)→egoGiftListPopup=null→내부 null guard→0개 반환을 Prefix로 대체
    [HarmonyPatch]
    static class Patch_CreateShopProductDataList
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIController");
                return t?.GetMethod("CreateShopProductDataList",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static bool Prefix(object __instance, object formats, object shopStaticData, object startBuffData, bool isStart, ref object __result)
        {
            try
            {
                var asm   = typeof(Server.HttpApiRequester).Assembly;
                var types = MDOfflineController.GetTypes(asm);
                var bf    = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                // 반환 타입에서 빈 리스트 생성 (List<DungeonShopProductBase>)
                var ctrlT    = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIController");
                var createM  = ctrlT?.GetMethod("CreateShopProductDataList", bf);
                var listType = createM?.ReturnType;
                if (listType == null) return true;
                var resultList = Activator.CreateInstance(listType);
                if (resultList == null) return true;
                var addM = listType.GetMethod("Add");
                if (addM == null) return true;

                // __instance 프로퍼티에서 직접 가져오기 (GetProperties가 IL2CPP에서 신뢰성 높음)
                object? model          = ctrlT?.GetProperty("_model",                 bf)?.GetValue(__instance);
                object? egoGiftPopupUI = ctrlT?.GetProperty("_egoGiftPurchasePopupUI", bf)?.GetValue(__instance);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] model={(model == null ? "null" : model.GetType().Name)} popupUI={(egoGiftPopupUI == null ? "null" : "OK")}");

                // EGO 기프트 슬롯 — 전체 목록
                var egoT = MDOfflineController.FindType(types, "DungeonShopProduct_EgoGift");
                if (egoT != null)
                {
                    ConstructorInfo? ctor = null;
                    foreach (var c in egoT.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                        if (c.GetParameters().Length > 2) { ctor = c; break; }

                    if (ctor != null)
                    {
                        var ps        = ctor.GetParameters();
                        var allIds    = Patch_ShopItemSlot_Initilize._allGiftIds;
                        // PriceString 타입 한 번만 탐색
                        var psT       = MDOfflineController.FindType(types, "DungeonShopPriceString");
                        FieldInfo? priceField = psT?.GetField("_price", bf);
                        MethodInfo? setPriceM = null;

                        for (int i = 0; i < allIds.Length; i++)
                        {
                            var args = new object?[ps.Length];
                            for (int j = 0; j < ps.Length; j++)
                            {
                                string tn = ps[j].ParameterType.Name;
                                if      (j == 0 && tn == "Int32")  args[j] = i;
                                else if (j == 1 && tn == "Int32")  args[j] = allIds[i];
                                else if (j == 2 && tn == "Int32")  args[j] = 0;
                                else if (tn == "Boolean")           args[j] = false;
                                else if (tn == "EgoGiftPurchasePopupUI") args[j] = egoGiftPopupUI;
                                else if (tn == "DungeonStartBuffShopData") args[j] = startBuffData;
                                else if (tn.Contains("IDungeon") || (tn.Contains("Model") && !tn.Contains("Static"))) args[j] = model;
                                else                                args[j] = null;
                            }
                            try
                            {
                                var prod = ctor.Invoke(args);
                                if (prod != null)
                                {
                                    if (psT != null && priceField != null)
                                    {
                                        var priceStr = Activator.CreateInstance(psT);
                                        priceField.SetValue(priceStr, 0);
                                        (setPriceM ??= prod.GetType().GetMethod("set_PriceString", bf))
                                            ?.Invoke(prod, new[] { priceStr });
                                    }
                                    addM.Invoke(resultList, new[] { prod });
                                }
                            }
                            catch { }
                        }
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] EgoGift 슬롯 {allIds.Length}개 생성");
                    }
                }

                // HEAL 슬롯
                var healT = MDOfflineController.FindType(types, "DungeonShopProduct_Heal");
                if (healT != null)
                {
                    ConstructorInfo? ctor = null;
                    foreach (var c in healT.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                        if (c.GetParameters().Length >= 1) { ctor = c; break; }
                    if (ctor != null)
                    {
                        var ps   = ctor.GetParameters();
                        var args = new object?[ps.Length];
                        for (int j = 0; j < ps.Length; j++)
                        {
                            string tn = ps[j].ParameterType.Name;
                            if      (j == 0 && tn == "Int32") args[j] = 0;
                            else if (j == 1 && tn == "Int32") args[j] = 0;
                            else if (tn == "Boolean")          args[j] = false;
                            else if (tn == "DungeonStartBuffShopData") args[j] = startBuffData;
                            else if (tn.Contains("IDungeon") || (tn.Contains("Model") && !tn.Contains("Static"))) args[j] = model;
                            else                               args[j] = null;
                        }
                        try { var p = ctor.Invoke(args); if (p != null) addM.Invoke(resultList, new[] { p }); }
                        catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Heal Ctor: {(ex.InnerException ?? ex).Message}"); }
                    }
                }

                // ChangeFormation 슬롯
                var cfT = MDOfflineController.FindType(types, "DungeonShopProduct_ChangeFormation");
                if (cfT != null)
                {
                    ConstructorInfo? ctor = null;
                    foreach (var c in cfT.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                        if (c.GetParameters().Length >= 1) { ctor = c; break; }
                    if (ctor != null)
                    {
                        var ps   = ctor.GetParameters();
                        var args = new object?[ps.Length];
                        for (int j = 0; j < ps.Length; j++)
                        {
                            string tn = ps[j].ParameterType.Name;
                            if      (tn == "Int32")   args[j] = 0;
                            else if (tn == "Boolean")  args[j] = false;
                            else if (tn == "DungeonStartBuffShopData") args[j] = startBuffData;
                            else if (tn.Contains("IDungeon") || (tn.Contains("Model") && !tn.Contains("Static"))) args[j] = model;
                            else                       args[j] = null;
                        }
                        try { var p = ctor.Invoke(args); if (p != null) addM.Invoke(resultList, new[] { p }); }
                        catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] CF Ctor: {(ex.InnerException ?? ex).Message}"); }
                    }
                }

                int count = (int)(resultList.GetType().GetProperty("Count")?.GetValue(resultList) ?? 0);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] CreateShopProductDataList mock: {count}개");
                __result = resultList;
                return false;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] CreateShopProductDataList mock: {(ex.InnerException ?? ex).Message}");
                return true;
            }
        }

        static Exception? Finalizer(Exception? __exception, ref object __result)
        {
            if (__exception != null)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] CreateShopProductDataList NRE: {(__exception.InnerException ?? __exception).Message}");
                return null;
            }
            return null;
        }
    }

    // BOSS 버튼 클릭 감지 → SendEnterMirrordungeonMapNodeBattleAfterChoice 직접 호출
    // 이유: TryMoveToHere는 배틀 팝업(부대 편성)을 열려다 실패 → HTTP 요청 미발송
    [HarmonyPatch]
    static class Patch_UIButton_OnPointerClick
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t   = asm.GetType("UIButton");
                if (t == null) return null;
                var bf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                return t.GetMethod("OnPointerClick", bf);
            }
            catch { return null; }
        }

        static void Postfix(MonoBehaviour __instance)
        {
            try
            {
                if (MDOfflineController.Instance == null || !MDOfflineController.Instance._shopExited) return;
                if (MDOfflineController.BossNodeGO == null) return;

                // btn_node GO → 부모 체인에서 BossNodeGO 확인
                var trans = __instance.transform;
                while (trans != null)
                {
                    if (trans.gameObject == MDOfflineController.BossNodeGO)
                    {
                        TrySendEnterBossNode();
                        return;
                    }
                    trans = trans.parent;
                }
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Patch_UIButton_OnPointerClick: {ex.Message}");
            }
        }

        // TryMoveToHere() 완전 우회 — 수감자 선택 패널 표시 후 전투 진입
        internal static StageStaticData? PendingStageData;
        internal static int PendingEncounterId = 9000003;

        static void TrySendEnterBossNode()
        {
            try
            {
                Patch_MirrorDungeonManager_Init.InjectPassingNodeIds(new[] { 2 });

                var stageData = Singleton<StaticDataManager>.Instance
                                    ?.GetDungeonStage(9000003, false, ENTER_STAGE_TYPE.MIRROR_DUNGEON);

                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] stageData={stageData?.GetType().Name ?? "null"}");

                if (stageData == null)
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] TrySendEnterBossNode: stageData null → 직접 진입");
                    StartBattleDirect(null);
                    return;
                }

                PendingStageData  = stageData;
                PendingEncounterId = 9000003;
                MDOfflineController.Instance?.ShowNativeFormationPanel(forBattle: true);
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TrySendEnterBossNode: {ex.Message}\n{ex.StackTrace}");
            }
        }

        internal static void StartBattleDirect(PlayerUnitFormation? formation)
        {
            try
            {
                var f = formation ?? Dungeon.DungeonProgressManager.GetUnitFormation();
                if (f == null || PendingStageData == null) return;
                var dbsm = new DungeonBattleStartManager();
                dbsm.StartStage(f, PendingStageData, null, PendingEncounterId, STAGE_TYPE.MIRROR_DUNGEON);
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] DungeonBattleStartManager.StartStage 호출 완료!");
                if (MDOfflinePlugin.CachedEgoGiftList == null)
                    Patch_ShopItemSlot_Initilize.InjectAllEgoGifts();
                MDOfflineController.PendingEgoGiftActivation = true;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] StartBattleDirect: {ex.Message}");
            }
        }
    }

    // DungeonProgressManager.GetUnitFormation() → 캐시된 PlayerUnitFormation 반환
    [HarmonyPatch(typeof(Dungeon.DungeonProgressManager), "GetUnitFormation")]
    static class Patch_GetUnitFormation
    {
        static bool Prefix(ref PlayerUnitFormation __result)
        {
            if (MDOfflinePlugin.CachedFormation == null)
                MDOfflinePlugin.CachedFormation = MockResponseBuilder.BuildPlayerUnitFormation();
            if (MDOfflinePlugin.CachedFormation != null)
            {
                __result = MDOfflinePlugin.CachedFormation;
                return false;
            }
            return true;
        }
    }

    // 상점 나가기(OnQuit) 하드코딩 — 원본은 CloseEvent HTTP 요청 후 콜백 대기로 멈춤
    [HarmonyPatch]
    static class Patch_ShopOnQuit
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly
                    .GetType("Dungeon.Shop.MirrorDungeonShopUIController");
                return t?.GetMethod("OnQuit",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }

        static bool Prefix(object __instance)
        {
            try
            {
                var bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var t = __instance.GetType();
                var m = t.GetMethod("CloseWithFade", bf)
                     ?? t.GetMethod("Back", bf)
                     ?? t.GetMethod("Close", bf);
                m?.Invoke(__instance, null);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] OnQuit → {m?.Name ?? "없음"} 호출");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] Patch_ShopOnQuit close: {ex.Message}");
            }

            // 상점 재오픈 방지 + 맵 갱신 (BOSS 노드 해제)
            if (MDOfflineController.Instance != null)
            {
                MDOfflineController.Instance.SetShopExited(true);
                MDOfflineController.Instance.RefreshMapAfterShopExit();
            }

            TryExitShopNode();
            return false;
        }

        static void TryExitShopNode()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var bf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

                var udmType    = asm.GetType("UserDataManager");
                var singletonT = asm.GetType("Singleton`1")!.MakeGenericType(udmType!);
                var udm        = singletonT.GetProperty("Instance", bf)?.GetValue(null);
                // MirrorDungeonSaveData 프로퍼티는 UserMirrorDungeonSaveData 를 직접 반환함
                var saveData   = udmType?.GetProperty("MirrorDungeonSaveData", bf)?.GetValue(udm);
                if (saveData == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryExitShopNode: saveData null"); return; }

                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] TryExitShopNode saveData type={saveData.GetType().Name}");

                var exitM = saveData.GetType().GetMethod("SendExitMirrorDungeonNode", bf);
                if (exitM == null)
                {
                    // 타입 이름이 달라 Manager일 수도 있음 → GetMirrordungeon 경유 시도
                    var getMdM = saveData.GetType().GetMethod("GetMirrordungeon", bf);
                    if (getMdM != null)
                    {
                        var ps2   = getMdM.GetParameters();
                        var inner = ps2.Length > 0 ? getMdM.Invoke(saveData, new object[] { 7 }) : getMdM.Invoke(saveData, null);
                        if (inner != null)
                            exitM = inner.GetType().GetMethod("SendExitMirrorDungeonNode", bf);
                        if (exitM != null) saveData = inner;
                    }
                }
                if (exitM == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] TryExitShopNode: SendExitMirrorDungeonNode null"); return; }

                var exitPs = exitM.GetParameters();
                exitM.Invoke(saveData, exitPs.Length == 0 ? null : new object?[exitPs.Length]);
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] SendExitMirrorDungeonNode 호출 성공");
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] TryExitShopNode: {ex.Message}");
            }
        }

        static Exception? Finalizer(Exception? __exception) => null;
    }

    // GetNodeModel NRE 억제: nodeList가 비어있을 때 currentNode=null → MirrorDungeonNodeUIModelCreateSet NRE
    [HarmonyPatch]
    static class Patch_GetNodeModel_NullSafe
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly.GetType("UserMirrorDungeonSaveData");
                return t?.GetMethod("GetNodeModel",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null)
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] GetNodeModel 억제: {__exception.Message}");
            return null;
        }
    }

    // OpenAsServerData 전체 Finalizer: DungeonShopProduct_ChangeFormation 등 내부 NRE 억제
    // OpenAsServerData는 MirrorDungeonShopUIController(부모)에 정의됨 → TargetMethod로 동적 탐색
    [HarmonyPatch]
    static class Patch_OpenAsServerData_Suppress
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var bf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                // 부모 클래스 먼저 탐색
                var t = asm.GetType("Dungeon.Shop.MirrorDungeonShopUIController")
                     ?? asm.GetType("Dungeon.Shop.MirrorDungeonShopUIController_Season5");
                return t?.GetMethod("OpenAsServerData", bf);
            }
            catch { return null; }
        }

        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null)
            {
                var inner = __exception.InnerException ?? __exception;
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] OpenAsServerData 억제: {inner.GetType().Name}: {inner.Message}");
            }
            else
            {
                MDOfflinePlugin.Log?.LogInfo("[MDOffline] OpenAsServerData 완료 (NRE 없음)");
            }
            return null;
        }
    }

    // ── OnPurchaseEgoGiftEvent 후크: 어떤 UI에서 구매해도 인벤토리에 추가 ────────
    [HarmonyPatch]
    static class Patch_OnPurchaseEgoGiftEvent
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                foreach (var t in MDOfflineController.GetTypes(typeof(Server.HttpApiRequester).Assembly))
                {
                    var m = t?.GetMethod("OnPurchaseEgoGiftEvent",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (m != null)
                    {
                        MDOfflinePlugin.Log?.LogInfo($"[MDOffline] OnPurchaseEgoGiftEvent 패치 대상: {t!.FullName}");
                        return m;
                    }
                }
                return null;
            }
            catch { return null; }
        }

        static void Prefix(int egoGiftId)
        {
            MDOfflinePlugin.Log?.LogInfo($"[MDOffline] OnPurchaseEgoGiftEvent({egoGiftId})");
            Patch_ShopItemSlot_Initilize.TryInjectEgoGift(egoGiftId);
            Patch_MirrorDungeonManager_Init.SetCostMax();
        }

        static Exception? Finalizer(Exception? __exception) => null;
    }

    // ── NRE 억제 패치들 ──────────────────────────────────────────────────────────
    [HarmonyPatch]
    static class Patch_SuppressUnitInfoControllerNRE
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly.GetType("BattleUI.Information.UnitInformationController");
                return t?.GetMethod("Init", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null) MDOfflinePlugin.Log?.LogWarning($"[MDOffline] UnitInformationController.Init NRE: {__exception.Message}");
            return null;
        }
    }

    [HarmonyPatch]
    static class Patch_SuppressTooltipNRE
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly.GetType("UnitInformation.UnitInfoTooltipUIBase");
                return t?.GetMethod("InitInteraction", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null) MDOfflinePlugin.Log?.LogWarning($"[MDOffline] InitInteraction NRE: {__exception.Message}");
            return null;
        }
    }

    [HarmonyPatch]
    static class Patch_SuppressGetAdditionalEgoGiftNRE
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly.GetType("UserMirrorDungeonSaveData");
                return t?.GetMethod("GetAdditionalEgoGiftAbilityNames", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception) => null;
    }

    // EgoGiftCombine 내부 테이블(_egoGiftCombineTierTable 등)이 null일 때
    // UpdateCombineData → CheckData → CreateCombineableIdList 에서 NRE 발생
    [HarmonyPatch]
    static class Patch_SuppressUpdateCombineData
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var t = typeof(Server.HttpApiRequester).Assembly.GetType("UserMirrorDungeonSaveData");
                return t?.GetMethod("UpdateCombineData", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception) => null;
    }

    // 노드 클릭 시 UpdateInMap → SetNodeSpriteStatusAfterPlayerMove → GetNodeModel 체인에서
    // MirrorDungeonNodeUIModelCreateSet 생성자가 NRE → SetBlackImage(false)가 안 불림 → 검정 화면
    [HarmonyPatch]
    static class Patch_SuppressNodeUIModelCreateSetCtor
    {
        static MethodBase? TargetMethod()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var t   = asm.GetType("Dungeon.Mirror.Map.MirrorDungeonNodeUIModelCreateSet");
                if (t == null) return null;
                var ctors = t.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return ctors.Length > 0 ? ctors[0] : null;
            }
            catch { return null; }
        }
        static Exception? Finalizer(Exception? __exception)
        {
            if (__exception != null)
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] NodeUIModelCreateSet NRE 억제: {__exception.Message}");
            return null;
        }
    }

    // ── SendRequest 패치 ─────────────────────────────────────────────────────────
    [HarmonyPatch(typeof(Server.HttpApiRequester), "SendRequest")]
    static class Patch_SendRequest
    {
        private static readonly string[] MdKeywords = { "mirrordungeon", "mirror-dungeon", "mirror_dungeon" };

        static bool Prefix(Server.HttpApiRequester __instance,
                            Server.HttpApiSchema httpApiSchema,
                            bool isUrgent)
        {
            try
            {
                string url     = httpApiSchema?.URL         ?? "(null)";
                string reqJson = httpApiSchema?.RequestJson ?? "{}";
                LogUrl(url, reqJson);
                if (!IsMdUrl(url)) return true;

                MDOfflinePlugin.Log?.LogInfo($"[INTERCEPT] {url}");
                string mock = MockResponseBuilder.Build(url, reqJson);
                MDOfflinePlugin.Log?.LogInfo($"[MOCK] {mock.Substring(0, Math.Min(200, mock.Length))}");
                httpApiSchema?.ResponseEvent?.Invoke(mock);
                return false;
            }
            catch (Exception ex) { MDOfflinePlugin.Log?.LogError($"[PATCH] {ex.Message}"); return true; }
        }

        internal static bool IsMdUrl(string url)
        {
            string lower = url.ToLowerInvariant();
            foreach (var kw in MdKeywords) if (lower.Contains(kw)) return true;
            return false;
        }

        private static void LogUrl(string url, string req)
        {
            try
            {
                string tag = IsMdUrl(url) ? "[MD]" : "    ";
                File.AppendAllText(MDOfflinePlugin.LogPath,
                    $"{tag} {url}\n      req: {req.Substring(0, Math.Min(300, req.Length))}\n");
            }
            catch { }
        }
    }

    // ── Mock 응답 빌더 ────────────────────────────────────────────────────────────
    static class MockResponseBuilder
    {
        private static OfflineRunState _run = new OfflineRunState();
        private const  int THEME_ID = 1517;
        private static string? _unitListJsonCache;

        public static string Build(string url, string requestJson)
        {
            MDOfflinePlugin.Log?.LogInfo($"[MDOffline][Mock] URL={url}");
            string lower = url.ToLowerInvariant();

            if (Has(lower, "reenter"))                                              return OnReEnter();
            if (Has(lower, "enter") && !Has(lower, "map") && !Has(lower, "node"))  return OnEnter();
            if (Has(lower, "selectthemefloor") || Has(lower, "select-theme-floor") ||
                Has(lower, "theme"))                                                 return OnSelectTheme();
            if (Has(lower, "startegogift") || Has(lower, "acquirestart"))           return OkSave();
            if (Has(lower, "mapnode") || Has(lower, "map-node") ||
                Has(lower, "mapnodeenter") || Has(lower, "enternode") ||
                Has(lower, "battleafterchoice") || Has(lower, "afterchoice") ||
                Has(lower, "nodebattle"))                                            return OnEnterNode(requestJson);
            if (Has(lower, "battlelog"))                                             return OkEmpty();
            if (Has(lower, "battlereward") || Has(lower, "battle-reward"))          return OkSave();
            if (Has(lower, "rewardegogift") || Has(lower, "reward-ego"))            return OkSave();
            if (Has(lower, "rejectreward") || Has(lower, "reject"))                 return OkEmpty();
            if (Has(lower, "updatemapnode") || Has(lower, "exitmap"))               return OkEmpty();
            if (Has(lower, "refreshshop") || Has(lower, "refresh-shop"))               return OkShopRefresh();
            if (Has(lower, "shop") || Has(lower, "purchase") || Has(lower, "sell") ||
                Has(lower, "heal") || Has(lower, "upgrade"))                        return OkSave();
            if (Has(lower, "constraint") || Has(lower, "updateunit") ||
                Has(lower, "units") || Has(lower, "combine") ||
                Has(lower, "egogift") || Has(lower, "starlight") ||
                Has(lower, "logerror") || Has(lower, "log-error"))                  return OkEmpty();
            if (Has(lower, "exitmirrordungeonnode") || Has(lower, "exit-mirror-dungeon-node") ||
                Has(lower, "exitmirrornode") || Has(lower, "exitnode"))             return OnExitShopNode();
            if (Has(lower, "exit") || Has(lower, "giveup") || Has(lower, "defeat")) return OnExit();
            if (Has(lower, "startbuff") || Has(lower, "start-buff"))                return OkEmpty();

            MDOfflinePlugin.Log?.LogWarning($"[UNKNOWN MD URL] {url}");
            return OkEmpty();
        }

        private static string OnEnter()
        {
            _run = new OfflineRunState();
            _unitListJsonCache = null;
            MDOfflinePlugin.Log?.LogInfo("[MD] Enter — 새 런");
            return OkSave();
        }

        private static string OnReEnter()
        {
            MDOfflinePlugin.Log?.LogInfo("[MD] ReEnter");
            return OkSave();
        }

        private static string OnSelectTheme()
        {
            _run.themeFloorId = THEME_ID;
            MDOfflinePlugin.Log?.LogInfo($"[MD] SelectTheme → {THEME_ID}");
            return OkSave();
        }

        private static string OnExit()
        {
            _run = new OfflineRunState();
            _unitListJsonCache = null;
            MDOfflinePlugin.Log?.LogInfo("[MD] Exit");
            return OkEmpty();
        }

        private static string OkSave() => Ok(BuildSaveData());
        private static string OkShopRefresh() =>
            Ok($@"{{""shopInfo"":{BuildShopInfoJson()}}}");

        // DUNGEON_SHOP_PRODUCT_TYPES: EGO_GIFT=3, HEAL=1, CHANGE_FORMATION=4
        private static string BuildShopInfoJson() => @"{
            ""slots"": [
                {""t"":""3"",""id"":9003,""s"":0},
                {""t"":""3"",""id"":9009,""s"":0},
                {""t"":""3"",""id"":9034,""s"":0},
                {""t"":""3"",""id"":9053,""s"":0},
                {""t"":""3"",""id"":9071,""s"":0},
                {""t"":""3"",""id"":9023,""s"":0},
                {""t"":""3"",""id"":9027,""s"":0},
                {""t"":""3"",""id"":9041,""s"":0},
                {""t"":""1"",""id"":0,""s"":0},
                {""t"":""4"",""id"":0,""s"":0}
            ],
            ""rc"": false,
            ""fre"": false,
            ""fkre"": false,
            ""cf"": 0,
            ""aec"": 0,
            ""aesp"": false
        }";

        // 노드 JSON: MakeNode(f, s, nid, e, eid, nextNids) 와 동일한 필드
        private static string NodeJson(int f, int s, int nid, int e, int eid, string nextNids) =>
            $@"{{""f"":{f},""s"":{s},""nid"":{nid},""e"":{e},""eid"":{eid},""nnids"":[{nextNids}]}}";

        private static readonly string AllNodes =
            $"{NodeJson(0,0,0,0,0,"1")},{NodeJson(0,1,1,10,0,"2")},{NodeJson(0,2,2,6,9000003,"")}";

        private static string BuildDungeonMap(int currentNodeId, string clearedNodeIds) =>
            $@"{{""floorIndex"":0,""nodeList"":[{AllNodes}],""currentNodeId"":{currentNodeId},""clearedNodeIds"":[{clearedNodeIds}]}}";

        private static string BuildSaveData(int currentNodeId = 0, string clearedNodeIds = "")
        {
            string units = GetDungeonUnitListJson();
            string ci = $@"{{
                ""eid"": {_run.themeFloorId},
                ""cost"": 200, ""usedcost"": 0,
                ""egs"": [], ""dul"": {units},
                ""rre"": [], ""pce"": [],
                ""pnids"": [], ""nr"": 0,
                ""startKeyword"": """", ""startBufPoint"": 0
            }}";
            return $@"{{
                ""dungeonId"": {_run.dungeonId}, ""idx"": {_run.typeIndex},
                ""currentInfo"": {ci}, ""dungeonMap"": {BuildDungeonMap(currentNodeId, clearedNodeIds)},
                ""shopInfo"": {BuildShopInfoJson()},
                ""isEndDungeon"": 0, ""isReset"": 0,
                ""choiceEventList"": [], ""statistics"": [], ""encounterstatistics"": [],
                ""version"": 1, ""startdate"": ""{DateTime.UtcNow:yyyy-MM-dd}""
            }}";
        }

        // 상점 노드 통과 후: currentNodeId=-1(맵 복귀) + SHOP 클리어 → encVal 변경 + BOSS 해제
        private static string OnExitShopNode() => Ok(BuildSaveData(currentNodeId: -1, clearedNodeIds: "1"));

        // 노드 진입: request JSON에서 nid 추출해 currentNodeId 반영
        private static string OnEnterNode(string requestJson)
        {
            int nid = 0;
            var m = System.Text.RegularExpressions.Regex.Match(requestJson, @"""nid""\s*:\s*(\d+)");
            if (m.Success) int.TryParse(m.Groups[1].Value, out nid);
            // BOSS(nid=2) 진입 시 SHOP(1) 이미 클리어 상태 유지
            string cleared = nid >= 2 ? "1" : "";
            MDOfflinePlugin.Log?.LogInfo($"[MDOffline] OnEnterNode nid={nid} cleared=[{cleared}]");
            return Ok(BuildSaveData(currentNodeId: nid, clearedNodeIds: cleared));
        }

        private static string GetDungeonUnitListJson()
        {
            if (_unitListJsonCache != null) return _unitListJsonCache;
            _unitListJsonCache = BuildDungeonUnitListJson();
            return _unitListJsonCache;
        }

        private static string BuildDungeonUnitListJson()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var sf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
                var iF  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

                var udmType  = asm.GetType("UserDataManager");
                var udmInst  = udmType?.GetProperty("Instance", sf)?.GetValue(null);
                var persObj  = udmType?.GetProperty("Personalities", iF)?.GetValue(udmInst);
                var pListObj = persObj?.GetType().GetProperty("_personalityList", iF)?.GetValue(persObj);
                var pArr     = pListObj?.GetType().GetProperty("_list", iF)?.GetValue(pListObj);
                if (pArr == null) { MDOfflinePlugin.Log?.LogWarning("[MDOffline] personalities 없음"); return "[]"; }

                int pCount  = (int)pArr.GetType().GetProperty("Count")!.GetValue(pArr)!;
                var indexer = pArr.GetType().GetProperty("Item")!;

                var persType     = asm.GetType("Personality");
                var idProp       = persType?.GetProperty("ID");
                var levelProp    = persType?.GetProperty("Level");
                var gacksungProp = persType?.GetProperty("Gacksung");

                var sb    = new StringBuilder("[");
                int added = 0;
                for (int pi = 0; pi < pCount && added < 12; pi++)
                {
                    try
                    {
                        var pObj     = indexer.GetValue(pArr, new object[] { pi });
                        int pid      = (int)idProp!.GetValue(pObj)!;
                        int level    = (int)levelProp!.GetValue(pObj)!;
                        int gacksung = (int)gacksungProp!.GetValue(pObj)!;
                        if (added > 0) sb.Append(",");
                        // pid/ch/cm/mhos/g/l/es/isp/sid = DungeonSaveUnitInfoFormat 실제 필드명
                        // upidx/mlos = MirrorDungeonSaveUnitInfoFormat 추가 필드
                        sb.Append($@"{{
                            ""pid"": {pid},
                            ""ch"": 100, ""cm"": 100, ""mhos"": 100,
                            ""g"": {gacksung}, ""l"": {level},
                            ""es"": [], ""isp"": 1, ""sid"": 0,
                            ""upidx"": {added}, ""mlos"": 0
                        }}");
                        added++;
                    }
                    catch (Exception ex) { MDOfflinePlugin.Log?.LogWarning($"[MDOffline] unit[{pi}]: {ex.Message}"); }
                }
                sb.Append("]");
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] dungeonUnitList {added}개 생성");
                return sb.ToString();
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] BuildDungeonUnitListJson: {ex.Message}");
                return "[]";
            }
        }

        // UserDataManager 수감자 목록 → PlayerUnitFormation (하드코딩, 선택 UI 없음)
        internal static PlayerUnitFormation? BuildPlayerUnitFormation()
        {
            try
            {
                var asm = typeof(Server.HttpApiRequester).Assembly;
                var bf  = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

                // UserDataManager.Instance.Formations.GetCurrentFormation() — 로비 편성 그대로 사용
                var udmType      = asm.GetType("UserDataManager");
                var udm          = udmType?.GetProperty("Instance", bf)?.GetValue(null);
                var formationsObj= udmType?.GetProperty("Formations", bf)?.GetValue(udm);
                var formationObj = formationsObj?.GetType().GetMethod("GetCurrentFormation", bf)?.Invoke(formationsObj, null);

                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] formationObj={formationObj?.GetType().Name ?? "null"}");

                if (formationObj is not Formation formation)
                {
                    MDOfflinePlugin.Log?.LogWarning("[MDOffline] BuildPlayerUnitFormation: Formation 캐스트 실패");
                    return null;
                }

                // SupportDataManager/RestrictParticipationData/excludeFunc은 미러던전 오프라인에서 불필요 → null
                var puf = new PlayerUnitFormation(formation, null!, null!, null!);
                MDOfflinePlugin.Log?.LogInfo($"[MDOffline] PlayerUnitFormation 생성 완료 (units={puf.PlayerUnits?.Count ?? 0})");
                return puf;
            }
            catch (Exception ex)
            {
                MDOfflinePlugin.Log?.LogWarning($"[MDOffline] BuildPlayerUnitFormation: {ex.Message}\n{ex.StackTrace}");
                return null;
            }
        }

        private static string Ok(string r) =>
            $@"{{""state"":""OK"",""result"":{r},""updated"":{{}},""synchronized"":{{}},""packetId"":0}}";
        private static string OkEmpty() =>
            @"{""state"":""OK"",""result"":{},""updated"":{},""synchronized"":{},""packetId"":0}";
        private static bool Has(string s, string sub) =>
            s.Contains(sub, StringComparison.OrdinalIgnoreCase);
    }

    class OfflineRunState
    {
        public int dungeonId    = 7;
        public int typeIndex    = 0;
        public int themeFloorId = 1517;
    }
}
