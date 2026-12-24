using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppMirror;
using Il2CppStarterAssets;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(ClimberCheckpoint.CheckpointMod), "攀爬动物存档点", "1.0.1", "local")]
[assembly: MelonGame(null, null)]

namespace ClimberCheckpoint
{
    /// <summary>
    /// 单个存档点：F5 记点（无限覆盖）、F7 手动回送、掉落后自动回送。
    /// 仅用于单人 / 好友房。
    /// </summary>
    public class CheckpointMod : MelonMod
    {
        static Vector3 slotPos;
        static float slotYaw;
        static bool hasSlot;

        static bool autoReturn = true;

        static Vector3 lastPos;
        static bool hasLastPos;
        static bool dumpedThisLevel;
        static float lastTeleportTime = -10f;
        static float lastResetHintTime = -10f;

        // 传送后校验：0.6 秒后看位置有没有真的落回目标
        static Vector3 verifyPos;
        static float verifyAt = -1f;
        static int teleportAttempts;

        static string hint = "等待进入关卡…";
        static float hintTime;

        // 队友面板（F6 打开/关闭）：列出房间里的其他玩家，点按钮操作
        // 面板默认关闭，屏幕上不显示任何东西；F6 打开后才出现，再按 F6 关闭
        static bool panelOpen;
        static bool cursorVisPrev;
        static CursorLockMode cursorLockPrev;
        static List<NetworkIdentity> panelOthers = new List<NetworkIdentity>();
        static float panelRefreshAt;

        static NetworkIdentity pullTgt;
        static float pullVerifyAt = -1f;
        static Vector3 pullWant;

        // 飞天（F4 开关）：WASD 平飞，空格上升，Ctrl/C 下降，Shift 加速
        static bool flying;
        static float flySpeed = 12f;
        static float flyBoostSpeed = 30f;



        public override void OnInitializeMelon()
        {
            MelonEvents.OnGUI.Subscribe(OnDrawGui, 0);
            MelonLogger.Msg("攀爬动物存档点已加载：F6 打开/关闭队友面板 / F4 飞天 / F5 保存 / F7 回送 / F8 自动回送 / F9 诊断（平时不显示任何东西）");
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            hasLastPos = false;
            dumpedThisLevel = false;
            if (panelOpen) ClosePanel();
            MelonLogger.Msg($"[存档点] 场景加载: {sceneName}");
        }

        // ---------------- 核心 ----------------

        public override void OnUpdate()
        {
            try
            {
                HandleKeys();

                var body = GetPlayerBody();
                if (body == null)
                {
                    hasLastPos = false;
                    return;
                }

                Vector3 pos = body.position;
                float now = Time.realtimeSinceStartup;

                if (!hasLastPos)
                {
                    lastPos = pos;
                    hasLastPos = true;
                    if (!dumpedThisLevel)
                    {
                        dumpedThisLevel = true;
                        MelonLogger.Msg($"[存档点] 已识别本地玩家: {body.name} @ {FormatPos(pos)}");
                        DumpDiagnostics();
                    }
                    return;
                }

                if (flying)
                {
                    FlyStep(body, pos);
                    pos = body.position;
                }

                if (panelOpen && now >= panelRefreshAt)
                {
                    RefreshPanelPlayers();
                    panelRefreshAt = now + 0.4f;
                }

                PullVerifyTick(pos, now);

                if (verifyAt > 0f && now >= verifyAt)
                {
                    verifyAt = -1f;
                    if (flying)
                    {
                        teleportAttempts = 0;
                        lastPos = pos;
                        return;
                    }
                    float d = Vector3.Distance(pos, verifyPos);
                    if (d > 8f)
                    {
                        teleportAttempts++;
                        if (teleportAttempts <= 2)
                        {
                            MelonLogger.Warning($"[存档点] 传送未生效：当前 {FormatPos(pos)}，目标 {FormatPos(verifyPos)}，重试第 {teleportAttempts} 次");
                            TeleportTo(verifyPos, slotYaw, "重试");
                        }
                        else
                        {
                            MelonLogger.Warning($"[存档点] 连续 3 次传送失败，当前位置 {FormatPos(pos)}，目标 {FormatPos(verifyPos)}");
                            SetHint("传送没生效：存档点可能悬空/在动的东西上，请站到固定地面重新按 F5");
                        }
                    }
                    else
                    {
                        MelonLogger.Msg($"[存档点] 传送确认生效，当前位置 {FormatPos(pos)}（目标 {FormatPos(verifyPos)}）");
                        teleportAttempts = 0;
                    }
                    return;
                }

                if (!flying && autoReturn && hasSlot && now - lastTeleportTime > 0.75f)
                {
                    float jump = Vector3.Distance(pos, lastPos);
                    float belowCp = slotPos.y - pos.y;

                    bool teleportedByGame = jump > 25f;
                    bool fellFarBelow = belowCp > 30f;

                    if (teleportedByGame || fellFarBelow)
                    {
                        MelonLogger.Msg($"[存档点] 触发回送：当前 {FormatPos(pos)}，存档点 {FormatPos(slotPos)}，落差 {belowCp:F1}m，帧间位移 {jump:F1}m");
                        if (now - lastResetHintTime > 1f)
                        {
                            lastResetHintTime = now;
                            SetHint(teleportedByGame
                                ? $"检测到掉落重置（瞬移 {jump:F0}m），已送回存档点"
                                : $"检测到坠落到存档点下方 {belowCp:F0}m，已送回存档点");
                        }
                        teleportAttempts = 0;
                        TeleportTo(slotPos, slotYaw, "自动回送");
                        return;
                    }
                }

                lastPos = pos;
            }
            catch (Exception e)
            {
                MelonLogger.Error("[存档点] Update 异常: " + e);
            }
        }

        static void HandleKeys()
        {
            if (Input.GetKeyDown(KeyCode.F5)) SaveSlot();
            if (Input.GetKeyDown(KeyCode.F4)) ToggleFly();
            if (Input.GetKeyDown(KeyCode.F7)) ReturnToSlot();
            if (Input.GetKeyDown(KeyCode.F8))
            {
                autoReturn = !autoReturn;
                SetHint("自动回送：" + (autoReturn ? "开" : "关"));
            }
            if (Input.GetKeyDown(KeyCode.F9)) DumpDiagnostics();
            if (Input.GetKeyDown(KeyCode.F6)) TogglePanel();
            if (panelOpen && Input.GetKeyDown(KeyCode.Escape)) ClosePanel();
        }

        // ---------------- 队友面板 ----------------

        static bool IsHost()
        {
            try { return NetworkServer.active; }
            catch { return false; }
        }

        static void RefreshPanelPlayers()
        {
            panelOthers = GetOtherPlayers();
        }

        static void TogglePanel()
        {
            if (panelOpen) { ClosePanel(); return; }
            panelOpen = true;
            cursorVisPrev = Cursor.visible;
            cursorLockPrev = Cursor.lockState;
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
            RefreshPanelPlayers();
            MelonLogger.Msg($"[面板] 打开队友面板（其他玩家 {panelOthers.Count} 人）");
        }

        static void ClosePanel()
        {
            if (!panelOpen) return;
            panelOpen = false;
            try
            {
                Cursor.visible = cursorVisPrev;
                Cursor.lockState = cursorLockPrev;
            }
            catch { }
            MelonLogger.Msg("[面板] 关闭队友面板");
        }

        // ---------------- 玩家互动 ----------------

        static List<NetworkIdentity> GetOtherPlayers()
        {
            var list = new List<NetworkIdentity>();
            try
            {
                var arr = UnityEngine.Object.FindObjectsOfType<NetworkIdentity>();
                if (arr == null) return list;
                for (int i = 0; i < arr.Length; i++)
                {
                    var ni = arr[i];
                    if (ni == null || ni.isLocalPlayer) continue;
                    if (ni.netId == 0) continue;
                    // 只认玩家：带 CharacterController 的才是角色本体
                    if (ni.GetComponent<CharacterController>() == null) continue;
                    list.Add(ni);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Error("[玩家] 扫描失败: " + e);
            }
            return list;
        }

        static string LabelOf(NetworkIdentity ni)
        {
            if (ni == null) return "?";
            try
            {
                var gp = ni.GetComponent<GamePlayer>();
                if (gp != null && !string.IsNullOrEmpty(gp.playerName)) return gp.playerName;
            }
            catch { }
            return ni.name;
        }

        static void GoToPlayer(NetworkIdentity p)
        {
            if (p == null)
            {
                SetHint("目标玩家不在了");
                RefreshPanelPlayers();
                return;
            }

            try
            {
                Transform tf = p.transform;
                Vector3 dest = tf.position + tf.right * 1.2f;
                teleportAttempts = 0;
                TeleportTo(dest, tf.eulerAngles.y, "去队友身边");
                SetHint($"已传送到 {LabelOf(p)} 身边");
                ClosePanel();
            }
            catch (Exception e)
            {
                MelonLogger.Error("[面板] 传送到队友异常: " + e);
            }
        }

        // ---------------- 飞天 ----------------

        static void ToggleFly()
        {
            var body = GetPlayerBody();
            if (body == null)
            {
                SetHint("还没进关卡，不能开飞天");
                return;
            }

            flying = !flying;
            if (flying)
            {
                ZeroVelocity(body);
                lastPos = body.position;
                MelonLogger.Msg($"[飞天] 开启 @ {FormatPos(body.position)}：WASD 平飞 / 空格上升 / Ctrl 下降 / Shift 加速 / F4 关闭");
                SetHint("飞天已开启：WASD 平飞 / 空格上升 / Ctrl 下降 / Shift 加速");
            }
            else
            {
                ZeroVelocity(body);
                lastPos = body.position;
                hasLastPos = true;
                MelonLogger.Msg($"[飞天] 关闭 @ {FormatPos(body.position)}");
                SetHint("飞天已关闭");
            }
        }

        static void ZeroVelocity(Transform body)
        {
            try
            {
                var rb = body.GetComponent<Rigidbody>();
                if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
            }
            catch { }
            try
            {
                var tpc = body.GetComponent<ThirdPersonController>();
                if (tpc != null) tpc._verticalVelocity = 0f;
            }
            catch { }
        }

        static void FlyStep(Transform body, Vector3 curPos)
        {
            try
            {
                float dt = Time.deltaTime;
                if (dt <= 0f) return;
                if (dt > 0.05f) dt = 0.05f;

                Vector3 fwd = body.forward;
                try
                {
                    var cam = Camera.main;
                    if (cam != null)
                    {
                        Vector3 cf = cam.transform.forward;
                        cf.y = 0f;
                        if (cf.sqrMagnitude > 0.0001f) fwd = cf.normalized;
                    }
                }
                catch { }
                Vector3 right = Vector3.Cross(Vector3.up, fwd);

                Vector3 dir = Vector3.zero;
                if (Input.GetKey(KeyCode.W)) dir += fwd;
                if (Input.GetKey(KeyCode.S)) dir -= fwd;
                if (Input.GetKey(KeyCode.D)) dir += right;
                if (Input.GetKey(KeyCode.A)) dir -= right;
                if (Input.GetKey(KeyCode.Space)) dir += Vector3.up;
                if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.C)) dir -= Vector3.up;

                bool boost = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                float speed = boost ? flyBoostSpeed : flySpeed;

                if (dir.sqrMagnitude > 0.0001f)
                {
                    Vector3 target = curPos + dir.normalized * speed * dt;
                    MoveBodyRaw(body, target);
                    lastPos = target;
                }
                else
                {
                    lastPos = curPos;
                }

                // 抵消角色控制器自己计算的重力，保证悬停不掉
                try
                {
                    var tpc = body.GetComponent<ThirdPersonController>();
                    if (tpc != null) tpc._verticalVelocity = 0f;
                }
                catch { }
                try
                {
                    var rb = body.GetComponent<Rigidbody>();
                    if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                }
                catch { }
            }
            catch (Exception e)
            {
                MelonLogger.Error("[飞天] 异常: " + e);
            }
        }

        /// <summary>无视碰撞直接把玩家挪到目标坐标（CharacterController 关一下再开）。</summary>
        static void MoveBodyRaw(Transform body, Vector3 target)
        {
            CharacterController cc = null;
            try { cc = body.GetComponent<CharacterController>(); } catch { }
            bool ccWasOn = cc != null && cc.enabled;
            if (ccWasOn) cc.enabled = false;
            body.position = target;
            if (ccWasOn) cc.enabled = true;
        }

        // ---------------- 拉人（面板按钮：只有房主能生效） ----------------

        static void PullPlayer(NetworkIdentity p)
        {
            var body = GetPlayerBody();
            if (body == null) { SetHint("先进入关卡再拉人"); return; }
            if (p == null) { SetHint("目标玩家不在了"); RefreshPanelPlayers(); return; }

            bool host = IsHost();

            // 只有房主（自己开房/做主机）才能向客户端发 RpcTeleport。
            // 不是房主时什么都不做，也不去改本地副本（改了自己画面动一下其实是假的，会被网络刷回去）。
            if (!host)
            {
                MelonLogger.Msg("[拉人] 跳过：当前不是房主（拉人只有房主开房时才能生效）");
                SetHint("你不是房主：拉人只有自己开房当房主时才有效（你进别人房间时无效）");
                return;
            }

            Vector3 want = body.position + body.forward * 1.3f;
            string rpc = "没发";
            NetworkTransformUnreliable nt = null;
            try { nt = p.GetComponent<NetworkTransformUnreliable>(); } catch { }
            if (nt == null)
            {
                MelonLogger.Warning($"[拉人] {LabelOf(p)} 身上没有 NetworkTransformUnreliable，拉不了");
                SetHint("目标身上没有同步组件，拉不了");
                return;
            }
            try { nt.RpcTeleport(want); rpc = "已发"; }
            catch (Exception e) { rpc = "异常:" + e.GetType().Name; MelonLogger.Warning("[拉人] RpcTeleport 异常: " + e); }

            // 不写本地副本：只让对方的客户端自己执行传送（OnTeleport），再由它同步回来。
            // 1 秒后校验对方真实位置，避免再出现“本地假成功”。
            pullTgt = p;
            pullWant = want;
            pullVerifyAt = Time.realtimeSinceStartup + 1.0f;
            MelonLogger.Msg($"[拉人] 房主拉 {LabelOf(p)} 到我面前 {FormatPos(want)}（房主={host}，RpcTeleport={rpc}）");
            SetHint($"房主指令已发：正在把 {LabelOf(p)} 拉过来…");
        }

        static void PullVerifyTick(Vector3 pos, float now)
        {
            if (pullVerifyAt <= 0f || now < pullVerifyAt) return;
            pullVerifyAt = -1f;
            if (pullTgt == null) return;
            Vector3 cur = pullTgt.transform.position;
            float d = Vector3.Distance(cur, pullWant);
            if (d > 4f)
            {
                MelonLogger.Warning($"[拉人] 没拉动：{LabelOf(pullTgt)} 还在 {FormatPos(cur)}，期望 {FormatPos(pullWant)}，偏差 {d:F1}m");
                SetHint("没拉动：对方客户端没接受房主的远程传送");
            }
            else
            {
                MelonLogger.Msg($"[拉人] 已拉到身边：{LabelOf(pullTgt)} 现在在 {FormatPos(cur)}");
                SetHint($"已把 {LabelOf(pullTgt)} 拉到我面前");
            }
        }
        static void SaveSlot()
        {
            var body = GetPlayerBody();
            if (body == null)
            {
                SetHint("还没有进入关卡，无法保存");
                return;
            }

            Vector3 p = body.position;
            float yaw = body.eulerAngles.y;
            bool overwriting = hasSlot;

            // 向下找脚下地面：站在空中（跳起来）按 F5 时把存档点吸到地面，
            // 否则会被冻在半空，一传送就继续往下掉。
            try
            {
                RaycastHit[] hits = Physics.RaycastAll(p + Vector3.up * 0.5f, Vector3.down, 25f);
                if (hits != null)
                {
                    float best = float.MaxValue;
                    RaycastHit bestHit = default;
                    bool found = false;
                    for (int i = 0; i < hits.Length; i++)
                    {
                        var c = hits[i].collider;
                        if (c == null) continue;
                        var ct = c.transform;
                        if (ct == body || ct.IsChildOf(body)) continue;   // 跳过自己身上的碰撞体
                        if (hits[i].distance < best) { best = hits[i].distance; bestHit = hits[i]; found = true; }
                    }

                    if (found)
                    {
                        float fall = p.y - bestHit.point.y;
                        if (fall > 0.6f)
                        {
                            p = bestHit.point + Vector3.up * 0.05f;
                            MelonLogger.Msg($"[存档点] 保存时吸附到地面：下降 {fall:F1}m，落点 {FormatPos(p)}");
                        }

                        // 提示：脚下是会动的物体（旋转机关、移动平台）时，存档点会漂
                        try
                        {
                            var rb = bestHit.collider.GetComponentInParent<Rigidbody>();
                            if (rb != null && !rb.isKinematic)
                                SetHint("注意：你脚下是会动的物体，存档点会跟着漂，建议站到固定地面再存");
                        }
                        catch { }
                    }
                    else
                    {
                        MelonLogger.Msg("[存档点] 保存时脚下 25m 内没有检测到地面（悬空）");
                    }
                }
            }
            catch (Exception e)
            {
                MelonLogger.Error("[存档点] 地面检测失败: " + e);
            }

            slotPos = p;
            slotYaw = yaw;
            hasSlot = true;
            teleportAttempts = 0;
            SetHint((overwriting ? "已覆盖存档点：" : "已保存存档点：") + FormatPos(slotPos));
            MelonLogger.Msg($"[存档点] {(overwriting ? "覆盖" : "保存")}位置 {FormatPos(slotPos)} 朝向 {slotYaw:F0}");
        }

        static void ReturnToSlot()
        {
            if (!hasSlot)
            {
                SetHint("还没有存档点，先按 F5 保存");
                return;
            }
            teleportAttempts = 0;
            TeleportTo(slotPos, slotYaw, "手动 F7");
            SetHint("已回到存档点");
        }

        /// <summary>取本地玩家身上真正在动的那一层 transform。</summary>
        static Transform GetPlayerBody()
        {
            NetworkIdentity ni = null;
            try { ni = NetworkClient.localPlayer; }
            catch { return null; }

            if (ni == null) return null;

            Transform root = ni.transform;
            if (root == null) return null;

            try
            {
                var cc = root.GetComponent<CharacterController>();
                if (cc != null) return root;

                var children = root.GetComponentsInChildren<CharacterController>();
                if (children != null && children.Length > 0 && children[0] != null)
                    return children[0].transform;
            }
            catch { }

            return root;
        }

        static void TeleportTo(Vector3 pos, float yaw, string reason)
        {
            var body = GetPlayerBody();
            if (body == null) return;

            Vector3 from = body.position;
            try
            {
                CharacterController cc = null;
                Rigidbody rb = null;
                try { cc = body.GetComponent<CharacterController>(); } catch { }
                try { rb = body.GetComponent<Rigidbody>(); } catch { }

                bool ccWasOn = cc != null && cc.enabled;
                if (ccWasOn) cc.enabled = false;

                body.position = pos;
                body.rotation = Quaternion.Euler(0f, yaw, 0f);

                if (rb != null)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }

                if (ccWasOn) cc.enabled = true;

                lastTeleportTime = Time.realtimeSinceStartup;
                lastPos = pos;
                hasLastPos = true;

                verifyPos = pos;
                verifyAt = Time.realtimeSinceStartup + 0.6f;

                MelonLogger.Msg($"[存档点] 传送({reason}) {FormatPos(from)} -> {FormatPos(pos)}");
            }
            catch (Exception e)
            {
                MelonLogger.Error("[存档点] 传送失败: " + e);
            }
        }

        // ---------------- 诊断 ----------------

        static void DumpDiagnostics()
        {
            try
            {
                var ni = NetworkClient.localPlayer;
                if (ni == null)
                {
                    MelonLogger.Msg("[诊断] localPlayer 为空（还没进关卡？）");
                    var cam0 = Camera.main;
                    if (cam0 != null) MelonLogger.Msg($"[诊断] 当前相机 {cam0.name} @ {FormatPos(cam0.transform.position)}");
                    return;
                }

                MelonLogger.Msg($"[诊断] localPlayer = {ni.name}  位置 {FormatPos(ni.transform.position)}  子物体 {ni.transform.childCount}");
                DumpTransform(ni.transform, 0);

                var cam = Camera.main;
                if (cam != null)
                    MelonLogger.Msg($"[诊断] Camera.main = {cam.name} @ {FormatPos(cam.transform.position)}");
            }
            catch (Exception e)
            {
                MelonLogger.Error("[诊断] 失败: " + e);
            }
        }

        static void DumpTransform(Transform t, int depth)
        {
            if (t == null || depth > 4) return;
            string pad = new string(' ', depth * 2);

            string comps = "";
            try
            {
                var arr = t.GetComponents<Component>();
                for (int i = 0; i < arr.Length; i++)
                {
                    var c = arr[i];
                    if (c == null) continue;
                    string typeName;
                    try { typeName = c.GetIl2CppType().Name; }
                    catch { typeName = c.GetType().Name; }
                    comps += typeName + ", ";
                }
            }
            catch { }

            MelonLogger.Msg($"{pad}- {t.name}  [{comps.TrimEnd(',', ' ')}]  @ {FormatPos(t.position)}");

            int n = t.childCount;
            for (int i = 0; i < n; i++)
                DumpTransform(t.GetChild(i), depth + 1);
        }

        // ---------------- HUD ----------------

        static void SetHint(string text)
        {
            hint = text;
            hintTime = Time.realtimeSinceStartup;
            MelonLogger.Msg("[存档点] " + text);
        }

        static string FormatPos(Vector3 v) => $"({v.x:F1}, {v.y:F1}, {v.z:F1})";

        // ---------------- 面板绘制（仅在 F6 打开时显示） ----------------

        static void OnDrawGui()
        {
            if (!panelOpen) return;
            try
            {
                float s = Mathf.Max(1f, Screen.height / 1080f);
                GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));

                float w = 680f;
                float rowH = 34f;
                int n = panelOthers != null ? panelOthers.Count : 0;
                int rows = Mathf.Max(1, n);
                float h = 242f + rows * (rowH + 6f);

                // 面板居中，避开屏幕顶部/角落（比如游戏时间等 HUD）
                float screenW = Screen.width / s;
                float screenH = Screen.height / s;
                float boxX = Mathf.Max(8f, (screenW - w) * 0.5f);
                float boxY = Mathf.Max(8f, (screenH - h) * 0.5f);
                Rect box = new Rect(boxX, boxY, w, h);
                GUI.Box(box, "");

                float x = box.x + 16f;
                float y = box.y + 10f;
                bool host = IsHost();

                GUI.Label(new Rect(x, y, w - 32f, 26f), "攀爬动物 · 队友面板（按 F6 或 Esc 关闭）");
                y += 26f;
                string slotText = hasSlot ? "已保存 " + FormatPos(slotPos) : "未设置";
                GUI.Label(new Rect(x, y, w - 32f, 22f), $"身份：{(host ? "房主（可把队友拉过来）" : "成员（拉人仅房主有效）")}    存档点：{slotText}");
                y += 28f;

                if (n == 0)
                {
                    GUI.Label(new Rect(x, y, w - 32f, 28f), "房间里没有其他玩家（联机进关卡后才会显示）");
                    y += rowH + 6f;
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        var p = panelOthers[i];
                        if (p == null) continue;
                        GUI.Label(new Rect(x, y + 5f, 220f, 26f), LabelOf(p));
                        if (GUI.Button(new Rect(x + 224f, y, 150f, rowH - 4f), "拉到我身边"))
                            PullPlayer(p);
                        if (GUI.Button(new Rect(x + 382f, y, 180f, rowH - 4f), "我传送到TA身边"))
                            GoToPlayer(p);
                        y += rowH + 6f;
                    }
                }

                y += 6f;
                GUI.Label(new Rect(x, y, w - 32f, 22f), "按键说明：");
                y += 24f;
                GUI.Label(new Rect(x, y, w - 32f, 22f), "F4 飞天开/关   F5 保存/覆盖存档点   F6 开/关本面板   Esc 关闭面板");
                y += 22f;
                GUI.Label(new Rect(x, y, w - 32f, 22f), "F7 回到存档点   F8 自动回送开关   F9 输出诊断日志");
                y += 22f;
                GUI.Label(new Rect(x, y, w - 32f, 22f), "飞天中：WASD 平飞，空格上升，Ctrl / C 下降，Shift 加速");
                y += 28f;

                float bw1 = 132f, bw2 = 152f, bw3 = 152f, bw4 = 144f;
                if (GUI.Button(new Rect(x, y, bw1, 30f), flying ? "飞天：开" : "飞天：关")) ToggleFly();
                if (GUI.Button(new Rect(x + bw1 + 8f, y, bw2, 30f), "保存/覆盖存档点")) SaveSlot();
                if (GUI.Button(new Rect(x + bw1 + bw2 + 16f, y, bw3, 30f), "回送到存档点")) ReturnToSlot();
                if (GUI.Button(new Rect(x + bw1 + bw2 + bw3 + 24f, y, bw4, 30f), autoReturn ? "自动回送：开" : "自动回送：关"))
                {
                    autoReturn = !autoReturn;
                    SetHint("自动回送：" + (autoReturn ? "开" : "关"));
                }
                y += 38f;

                string msg = (Time.realtimeSinceStartup - hintTime < 8f) ? hint : "";
                GUI.Label(new Rect(x, y, w - 32f, 24f), msg);

                GUI.matrix = Matrix4x4.identity;
            }
            catch (Exception e)
            {
                try { GUI.matrix = Matrix4x4.identity; } catch { }
                MelonLogger.Error("[面板] 绘制异常: " + e);
            }
        }
    }
}
