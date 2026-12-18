using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 动态 mesh 原点（验证功能）：
    /// 把当前飞机的全部 mesh 复制到世界原点渲染，独立座舱相机放原点固定视角看整机。
    /// 飞机在世界大坐标下的原版模型由主相机隐藏（CockpitLayer），原点副本坐标恒小 → float32 精度极限。
    /// 副本每帧 = 原始 renderer 世界变换 - 飞机位置（动态同步，自动跟随旋翼/襟翼/挂架/损坏网格/LOD/显隐）。
    /// 参考：Cockpit3D.cs（RealisticCombat 近裁面抖动解决方案）。
    /// </summary>
    internal static class MeshOriginCore
    {
        private const int CockpitLayer = 30;

        private static GameObject _root;                                    // 副本根（position=0）
        private static Camera _cam;                                         // 原点座舱相机
        private static readonly List<(Renderer orig, Renderer copy)> _pairs = new List<(Renderer, Renderer)>();
        private static readonly List<(GameObject go, int layer)> _savedLayers = new List<(GameObject, int)>();
        private static ObjectBase _host;
        private static int _origMainCullingMask = -1;
        private static float _origNear;
        private static Vector3 _viewOffset = new Vector3(0f, 0.25f, -1.0f); // 固定外部视角：飞机本地系机尾后上方

        /// <summary>切换动态 mesh 原点开/关（面板调用）。</summary>
        public static void Toggle()
        {
            MeshOriginState.Active = !MeshOriginState.Active;
            if (MeshOriginState.Active) Enter();
            else Exit();
        }

        private static void Enter()
        {
            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (host == null || host.transform == null)
            {
                MeshOriginState.Active = false;
                MoreCameraDebug.Info("MoreCamera: 原点显示开启失败，无宿主");
                return;
            }
            _host = host;

            var cm = Singleton<CameraManager>.Instance;
            var cur = cm != null ? cm.getCurrentCamera() : null;
            Camera main = cur != null ? cur.getCamera() : null;
            if (main != null)
            {
                _origMainCullingMask = main.cullingMask;
                main.cullingMask &= ~(1 << CockpitLayer);   // 主相机隐藏远处原版飞机
                _origNear = main.nearClipPlane;
            }

            // 飞机自身设座舱层（记录原层，退出恢复）
            _savedLayers.Clear();
            SetLayerRecursively(host.transform, CockpitLayer, _savedLayers);

            DumpRenderers(host);
            BuildCopies(host);
            EnsureCam(main);

            MoreCameraDebug.Info($"MoreCamera: 原点显示开启 飞机={host.transform.name} renderer={_pairs.Count} 相机={(_cam != null)}");
        }

        private static void Exit()
        {
            _host = null;
            var cm = Singleton<CameraManager>.Instance;
            var cur = cm != null ? cm.getCurrentCamera() : null;
            Camera main = cur != null ? cur.getCamera() : null;
            if (main != null && _origMainCullingMask != -1)
            {
                main.cullingMask = _origMainCullingMask;
                main.nearClipPlane = _origNear;
            }
            RestoreLayers();
            DestroyCopies();
            if (_cam != null) _cam.enabled = false;
            MoreCameraDebug.Info("MoreCamera: 原点显示关闭");
        }

        /// <summary>每帧调用（CameraManager.OnLateUpdate Postfix 统一调度）。</summary>
        public static void Apply(CameraManager cm)
        {
            if (!MeshOriginState.Active || _host == null || _host.transform == null || _root == null) return;
            var cur = cm != null ? cm.getCurrentCamera() : null;
            if (cur == null) return;

            Vector3 hostPos = _host.transform.position;
            Quaternion baseRot = _host.transform.rotation;

            // 副本 = 原始世界变换 - 飞机位置（相对飞机，原点附近小坐标）
            for (int i = 0; i < _pairs.Count; i++)
            {
                var p = _pairs[i];
                if (p.orig == null || p.copy == null) continue;
                p.copy.transform.position = p.orig.transform.position - hostPos;
                p.copy.transform.rotation = p.orig.transform.rotation;
                p.copy.transform.localScale = p.orig.transform.lossyScale;
                p.copy.enabled = p.orig.enabled;
                p.copy.gameObject.SetActive(p.orig.gameObject.activeSelf);
            }

            // 座舱相机：原点 + 固定外部视角（机尾后上方看整机），随机身姿态
            if (_cam != null && _cam.enabled)
            {
                Vector3 offset = baseRot * _viewOffset;
                _cam.transform.position = offset;
                _cam.transform.rotation = baseRot * Quaternion.LookRotation(-_viewOffset);
                var mainC = cur.getCamera();
                if (mainC != null) _cam.fieldOfView = mainC.fieldOfView;
            }
        }

        /// <summary>dump 当前飞机 renderer 清单（验证 mesh 结构与 SkinnedMeshRenderer 情况）。</summary>
        private static void DumpRenderers(ObjectBase host)
        {
            try
            {
                Renderer[] rs = host.transform.GetComponentsInChildren<Renderer>(true);
                MoreCameraDebug.Info($"MoreCamera: 原点显示 dump renderer 总数={rs.Length}");
                int mf = 0, smr = 0, other = 0;
                foreach (var r in rs)
                {
                    if (r is SkinnedMeshRenderer) smr++;
                    else if (r is MeshRenderer) mf++;
                    else other++;
                }
                MoreCameraDebug.Info($"MoreCamera: MeshRenderer={mf} SkinnedMeshRenderer={smr} 其他={other}");
                foreach (var r in rs)
                    MoreCameraDebug.Diag($"  RENDERER {r.GetType().Name} name={r.name} active={r.gameObject.activeSelf} enabled={r.enabled} parent={r.transform.parent?.name}");
            }
            catch (Exception e) { MoreCameraDebug.Info("MoreCamera: dump renderer 异常: " + e); }
        }

        /// <summary>构建原点副本：每个 MeshRenderer 建一个副本节点（共享 sharedMesh/sharedMaterial，零复制）。</summary>
        private static void BuildCopies(ObjectBase host)
        {
            DestroyCopies();
            _root = new GameObject("PN_MoreCameraOriginMesh");
            _root.transform.position = Vector3.zero;

            Vector3 hostPos = host.transform.position;
            Renderer[] rs = host.transform.GetComponentsInChildren<Renderer>(true);
            foreach (var orig in rs)
            {
                if (!(orig is MeshRenderer mr)) continue;        // 先只处理静态网格
                var mf = orig.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;

                var go = new GameObject("Copy_" + orig.name);
                go.transform.SetParent(_root.transform, false);
                go.layer = CockpitLayer;
                var cmf = go.AddComponent<MeshFilter>();
                cmf.sharedMesh = mf.sharedMesh;
                var cmr = go.AddComponent<MeshRenderer>();
                cmr.sharedMaterials = mr.sharedMaterials;
                cmr.enabled = mr.enabled;
                go.transform.position = orig.transform.position - hostPos;
                go.transform.rotation = orig.transform.rotation;
                go.transform.localScale = orig.transform.lossyScale;
                _pairs.Add((orig, cmr));
            }
            MoreCameraDebug.Info($"MoreCamera: 原点副本构建完成 {_pairs.Count} 个");
        }

        /// <summary>确保原点座舱相机存在（只渲染飞机层，near/far 覆盖整机尺度）。</summary>
        private static void EnsureCam(Camera main)
        {
            if (_cam == null)
            {
                var go = new GameObject("PN_MoreCameraOriginCam");
                _cam = go.AddComponent<Camera>();
                _cam.clearFlags = CameraClearFlags.Depth;   // 叠加在主画面上
                _cam.cullingMask = 1 << CockpitLayer;       // 只渲染飞机层
                _cam.nearClipPlane = 0.001f;                // 7cm，眼位近处不裁
                _cam.farClipPlane = 2f;                     // 覆盖整机（约 134m）
                _cam.depth = 10f;                           // 高于主相机
            }
            _cam.enabled = true;
            if (main != null) _cam.fieldOfView = main.fieldOfView;
        }

        private static void DestroyCopies()
        {
            _pairs.Clear();
            if (_root != null) { UnityEngine.Object.Destroy(_root); _root = null; }
        }

        /// <summary>把物体及其子物体设到指定层，并记录原层（退出恢复用）。</summary>
        private static void SetLayerRecursively(Transform t, int layer, List<(GameObject, int)> saved)
        {
            if (t == null) return;
            saved.Add((t.gameObject, t.gameObject.layer));
            t.gameObject.layer = layer;
            foreach (Transform c in t)
                SetLayerRecursively(c, layer, saved);
        }

        private static void RestoreLayers()
        {
            foreach (var s in _savedLayers)
                if (s.go != null) s.go.layer = s.layer;
            _savedLayers.Clear();
        }
    }
}
