#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
#if !UNITY_2021_2_OR_NEWER
using PrefabStageUtility = UnityEditor.Experimental.SceneManagement.PrefabStageUtility;
#endif
using UnityEngine;

namespace UGF.EditorTools.Psd2UGUI
{
    /// <summary>
    /// Fatcat定制: 管线桥 —— 让外部智能体（DSH / Claude / 其他）通过文件队列驱动插件。
    ///
    /// 目录: &lt;工程&gt;/Library/Psd2UIFormBridge/
    ///   heartbeat.json   桥每 5 秒写一次，外部靠 mtime 判断 Unity 是否在线
    ///   cmd-*.json       外部写入命令
    ///   result-*.json    桥写回结果
    ///   processed/       处理过的命令留档（最多保留 50 个）
    ///
    /// 设计约定：
    ///   * 不弹任何窗口。管线模式下阻塞式对话框会把 Unity 主线程停住，桥也就死了。
    ///     需要人决策的场合一律返回 state=needs_input，由外部智能体去问用户。
    ///   * 一次只跑一条命令，步骤跨帧推进（打开 prefab 之类的操作要等一帧才就绪）。
    ///   * 编译中 / 播放模式下不执行，避免半成品状态。
    /// </summary>
    [InitializeOnLoad]
    internal static class Psd2UIFormBridge
    {
        internal const int Protocol = 1;
        internal const string EnabledPrefKey = "Fatcat.Psd2UIFormBridge.Enabled";

        private const double PollInterval = 0.5;
        private const double HeartbeatInterval = 5.0;
        private const int MaxProcessedFiles = 50;

        private static string _dir;
        private static double _nextPoll;
        private static double _nextHeartbeat;

        // 当前正在执行的命令（跨帧状态）
        private static BridgeCommand _command;
        private static string _commandPath;
        private static BridgeResult _result;
        private static int _stepIndex;
        private static Psd2UIFormConverter _converter;
        private static double _waitDeadline;
        private static bool _openAttempted;

        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(EnabledPrefKey, true);
            set
            {
                EditorPrefs.SetBool(EnabledPrefKey, value);
                if (value) { EnsureDirectory(); WriteHeartbeat(); }
                Debug.Log("[Psd2UIForm] 管线桥已" + (value ? "启用" : "禁用"));
            }
        }

        static Psd2UIFormBridge()
        {
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
        }

        [MenuItem("Tools/PSD2UIForm/管线桥/启用", priority = 200)]
        private static void MenuEnable() => Enabled = true;

        [MenuItem("Tools/PSD2UIForm/管线桥/禁用", priority = 201)]
        private static void MenuDisable() => Enabled = false;

        [MenuItem("Tools/PSD2UIForm/管线桥/打开队列目录", priority = 202)]
        private static void MenuOpenDir()
        {
            EnsureDirectory();
            EditorUtility.RevealInFinder(_dir);
        }

        [MenuItem("Tools/PSD2UIForm/管线桥/立即写心跳", priority = 203)]
        private static void MenuHeartbeat()
        {
            EnsureDirectory();
            WriteHeartbeat();
            Debug.Log("[Psd2UIForm] 心跳: " + Path.Combine(_dir, "heartbeat.json"));
        }

        // ---------------------------------------------------------------- 主循环

        private static void Tick()
        {
            if (!Enabled) return;

            double now = EditorApplication.timeSinceStartup;
            if (now >= _nextHeartbeat)
            {
                _nextHeartbeat = now + HeartbeatInterval;
                EnsureDirectory();
                WriteHeartbeat();
            }

            if (_command != null)
            {
                AdvanceCommand();
                return;
            }

            if (now < _nextPoll) return;
            _nextPoll = now + PollInterval;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) return;

            string next = TakeNextCommand();
            if (next != null) BeginCommand(next);
        }

        // ---------------------------------------------------------------- 队列

        private static void EnsureDirectory()
        {
            if (_dir != null) return;
            string root = Directory.GetParent(Application.dataPath).FullName;
            _dir = Path.Combine(root, "Library", "Psd2UIFormBridge");
            Directory.CreateDirectory(_dir);
            Directory.CreateDirectory(Path.Combine(_dir, "processed"));
        }

        private static string TakeNextCommand()
        {
            var files = Directory.GetFiles(_dir, "cmd-*.json")
                .OrderBy(File.GetLastWriteTimeUtc)
                .ToArray();
            return files.Length == 0 ? null : files[0];
        }

        private static void BeginCommand(string path)
        {
            _commandPath = path;
            _command = null;
            _result = null;
            _converter = null;
            _stepIndex = 0;
            _waitDeadline = 0;
            _openAttempted = false;

            try
            {
                string text = ReadTextShared(path);
                _command = JsonUtility.FromJson<BridgeCommand>(text);
            }
            catch (Exception ex)
            {
                Fail("命令文件解析失败: " + ex.Message, path);
                return;
            }

            if (_command == null || string.IsNullOrEmpty(_command.id))
            {
                Fail("命令缺少 id", path);
                return;
            }
            if (_command.steps == null || _command.steps.Length == 0)
            {
                Fail("命令没有 steps", path);
                return;
            }

            _result = new BridgeResult
            {
                id = _command.id,
                protocol = Protocol,
                state = "running",
                unityVersion = Application.unityVersion,
                steps = _command.steps.Select(s => new BridgeStep { name = s }).ToArray()
            };
            WriteResult();
        }

        private static void AdvanceCommand()
        {
            if (_result == null) { _command = null; return; }

            // State 可能被步骤改成 needs_input / failed
            if (_result.state != "running") { FinishCommand(); return; }

            if (_stepIndex >= _command.steps.Length)
            {
                _result.state = "done";
                FinishCommand();
                return;
            }

            string stepName = _command.steps[_stepIndex];
            var step = _result.steps[_stepIndex];
            if (step.name != stepName) step.name = stepName;

            StepStatus status;
            try
            {
                status = RunStep(stepName, step);
            }
            catch (Exception ex)
            {
                step.ok = false;
                step.error = ex.ToString();
                _result.state = "failed";
                _result.error = stepName + ": " + ex.Message;
                FinishCommand();
                return;
            }

            if (status == StepStatus.Waiting)
            {
                if (EditorApplication.timeSinceStartup > _waitDeadline)
                {
                    if (_waitDeadline <= 0)
                    {
                        // 第一次等待，给 10 秒宽限
                        _waitDeadline = EditorApplication.timeSinceStartup + 10;
                        return;
                    }
                    step.ok = false;
                    step.error = "等待超时（Unity 可能卡在某个窗口或正在重载域）";
                    _result.state = "failed";
                    _result.error = stepName + ": " + step.error;
                    FinishCommand();
                }
                return;
            }

            _waitDeadline = 0;
            if (status == StepStatus.Failed)
            {
                _result.state = "failed";
                _result.error = stepName + ": " + step.error;
                FinishCommand();
                return;
            }

            step.ok = true;
            _stepIndex++;
            WriteResult();
        }

        private static void FinishCommand()
        {
            WriteResult();
            ArchiveCommand();
            _command = null;
            _result = null;
            _converter = null;
            _commandPath = null;
            _stepIndex = 0;
        }

        private static void Fail(string message, string path)
        {
            var result = new BridgeResult
            {
                id = Path.GetFileNameWithoutExtension(path),
                protocol = Protocol,
                state = "failed",
                error = message,
                unityVersion = Application.unityVersion,
                steps = new BridgeStep[0]
            };
            try
            {
                WriteJsonAtomic(ResultPath(result.id), JsonUtility.ToJson(result, true));
            }
            catch (Exception ex)
            {
                Debug.LogError("[Psd2UIForm] 写回失败结果出错: " + ex.Message);
            }
            ArchiveCommand();
            _command = null;
            _result = null;
        }

        private static void ArchiveCommand()
        {
            if (string.IsNullOrEmpty(_commandPath)) return;
            try
            {
                string target = Path.Combine(_dir, "processed", Path.GetFileName(_commandPath));
                if (File.Exists(target)) File.Delete(target);
                File.Move(_commandPath, target);

                var old = Directory.GetFiles(Path.Combine(_dir, "processed"))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(MaxProcessedFiles)
                    .ToArray();
                foreach (var f in old)
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Psd2UIForm] 归档命令失败: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- 步骤

        private enum StepStatus { Done, Waiting, Failed }

        private static StepStatus RunStep(string name, BridgeStep step)
        {
            switch (name)
            {
                case "parse": return StepParse(step);
                case "diagnose": return StepDiagnose(step);
                case "detectReuse": return StepDetectReuse(step);
                case "detectSlice": return StepDetectSlice(step);
                default:
                    step.error = "未知步骤: " + name + "（当前桥支持 parse / diagnose / detectReuse / detectSlice）";
                    return StepStatus.Failed;
            }
        }

        private static StepStatus StepParse(BridgeStep step)
        {
            if (string.IsNullOrEmpty(_command.psd))
            {
                step.error = "命令缺少 psd 字段";
                return StepStatus.Failed;
            }
            if (!Psd2UIFormConverter.ParsePsd2LayerPrefab(_command.psd, null, true))
            {
                step.error = "解析 PSD 失败（详细原因见 Console）: " + _command.psd;
                return StepStatus.Failed;
            }
            _converter = FindConverterInStage(_command.psd);
            return _converter != null ? StepStatus.Done : StepStatus.Waiting;
        }

        private static StepStatus EnsureConverter(BridgeStep step)
        {
            if (_converter != null) return StepStatus.Done;

            var inStage = FindConverterInStage(_command.psd);
            if (inStage != null) { _converter = inStage; return StepStatus.Done; }

            string prefabPath = EditorPrefabPath(_command.psd);
            if (string.IsNullOrEmpty(prefabPath) || !File.Exists(prefabPath))
            {
                step.error = "编辑器 prefab 不存在，请先执行 parse: " + prefabPath;
                return StepStatus.Failed;
            }
            // 只开一次，避免每帧重复 OpenPrefab
            if (_openAttempted) return StepStatus.Waiting;
            _openAttempted = true;
            Psd2UIFormConverter.OpenPsdLayerEditor(prefabPath);
            return StepStatus.Waiting;   // 下一帧再取
        }

        /// <summary>只读诊断：报告 converter 的加载状态和若干图层的渲染结果。</summary>
        private static StepStatus StepDiagnose(BridgeStep step)
        {
            var ready = EnsureConverter(step);
            if (ready != StepStatus.Done) return ready;

            var converter = _converter;
            var nodes = converter.GetComponentsInChildren<PsdLayerNode>(true)
                .Where(n => n != null).ToArray();

            var diag = new BridgeDiagnostics
            {
                psdName = converter.PsdAssetName ?? string.Empty,
                psdInstanceLoaded = converter.PsdInstance != null,
                nodeCount = nodes.Length,
                boundNodes = nodes.Count(n => n.BindPsdLayer != null),
                exportableNodes = nodes.Count(n => n.NeedExportImage()),
                aiTargets = nodes.Count(n => n.IsAiTarget),
                jsonInstanceNull = Psd2UIFormConverter.Instance == null
            };

            var samples = nodes
                .Where(n => n.BindPsdLayer != null && n.NeedExportImage())
                .Take(6).ToArray();
            var list = new List<BridgeSample>();
            foreach (var node in samples)
            {
                var sample = new BridgeSample { node = node.name };
                Texture2D texture = null;
                try
                {
                    texture = node.CreateFullResolutionTexture();
                    if (texture != null)
                    {
                        sample.width = texture.width;
                        sample.height = texture.height;
                        sample.rendered = true;
                    }
                }
                catch (Exception ex)
                {
                    sample.note = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
                }
                list.Add(sample);
            }
            diag.samples = list.ToArray();

            // 复用走的是「按 PSD 图层尺寸分桶」——把分桶结果打出来，看看到底有没有同尺寸组。
            var buckets = new Dictionary<string, List<string>>();
            foreach (var node in nodes)
            {
                if (node.BindPsdLayer == null || !node.NeedExportImage()) continue;
                var layer = node.BindPsdLayer;
                int w = layer.Right - layer.Left, h = layer.Bottom - layer.Top;
                if (w <= 0 || h <= 0) continue;
                string key = w + "x" + h;
                if (!buckets.TryGetValue(key, out var names)) buckets.Add(key, names = new List<string>());
                names.Add(node.name);
            }
            diag.buckets = buckets
                .Where(p => p.Value.Count > 1)
                .OrderByDescending(p => p.Value.Count)
                .Take(8)
                .Select(p => new BridgeBucket { size = p.Key, count = p.Value.Count, nodes = p.Value.Take(8).ToArray() })
                .ToArray();

            // 对前 3 个多成员分组里的每个成员算一次哈希，直接看"像素到底一不一致"。
            foreach (var bucket in diag.buckets.Take(3))
            {
                var hashes = new List<string>();
                foreach (var name in bucket.nodes)
                {
                    var node = nodes.FirstOrDefault(n => n != null && n.name == name);
                    if (node == null) { hashes.Add("?"); continue; }
                    Texture2D texture = null;
                    try
                    {
                        texture = node.CreateFullResolutionTexture();
                        if (texture == null) { hashes.Add("render-null"); continue; }
                        var raw = texture.GetRawTextureData<byte>();
                        ulong hash = 14695981039346656037UL;
                        for (int i = 0; i < raw.Length; i++) { hash ^= raw[i]; hash *= 1099511628211UL; }
                        hashes.Add(hash.ToString("x8") + "/" + raw.Length);
                    }
                    catch (Exception ex) { hashes.Add("err:" + ex.GetType().Name); }
                    finally { if (texture != null) UnityEngine.Object.DestroyImmediate(texture); }
                }
                bucket.hashes = hashes.ToArray();
            }

            // 九宫格走的是「渲染后算边框」——把前几个可导出图层的实际边框打出来对比。
            var borders = new List<BridgeBorder>();
            foreach (var node in nodes.Where(n => n.BindPsdLayer != null && n.NeedExportImage()).Take(8))
            {
                var item = new BridgeBorder { node = node.name };
                Texture2D texture = null;
                try
                {
                    texture = node.CreateFullResolutionTexture();
                    if (texture != null)
                    {
                        item.width = texture.width;
                        item.height = texture.height;
                        var border = UGUIParser.CalculateTexture9SliceBorder(texture);
                        item.left = Mathf.RoundToInt(border.x);
                        item.bottom = Mathf.RoundToInt(border.y);
                        item.right = Mathf.RoundToInt(border.z);
                        item.top = Mathf.RoundToInt(border.w);
                    }
                }
                catch (Exception ex)
                {
                    item.note = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
                }
                borders.Add(item);
            }
            diag.borders = borders.ToArray();

            step.diag = diag;
            return StepStatus.Done;
        }

        private static StepStatus StepDetectReuse(BridgeStep step)
        {
            var ready = EnsureConverter(step);
            if (ready != StepStatus.Done) return ready;

            var found = ReuseTagFinder.Find(_converter, out string error);
            step.reuse = new BridgeReuse
            {
                groups = found.Count == 0 ? 0 : found.Select(f => f.Source).Distinct().Count(),
                redundant = found.Count,
                items = found.Select(f => new BridgeReuseItem
                {
                    node = f.Node != null ? f.Node.name : string.Empty,
                    target = f.Source != null ? f.Source.name : string.Empty,
                    width = f.Width,
                    height = f.Height,
                    warning = f.Warning
                }).ToArray()
            };
            if (!string.IsNullOrEmpty(error) && found.Count == 0) step.error = error;
            return StepStatus.Done;
        }

        private static StepStatus StepDetectSlice(BridgeStep step)
        {
            var ready = EnsureConverter(step);
            if (ready != StepStatus.Done) return ready;

            var found = SliceTagFinder.Find(_converter, out string error);
            step.slice = new BridgeSlice
            {
                candidates = found.Count,
                items = found.Select(f => new BridgeSliceItem
                {
                    node = f.Node != null ? f.Node.name : string.Empty,
                    width = f.Width,
                    height = f.Height,
                    left = Mathf.RoundToInt(f.Border.x),
                    bottom = Mathf.RoundToInt(f.Border.y),
                    right = Mathf.RoundToInt(f.Border.z),
                    top = Mathf.RoundToInt(f.Border.w),
                    centerWidth = f.CenterWidth,
                    centerHeight = f.CenterHeight,
                    note = f.Note
                }).ToArray()
            };
            if (!string.IsNullOrEmpty(error) && found.Count == 0) step.error = error;
            return StepStatus.Done;
        }

        // ---------------------------------------------------------------- 工具

        private static Psd2UIFormConverter FindConverterInStage(string psd)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || stage.prefabContentsRoot == null) return null;
            var converter = stage.prefabContentsRoot.GetComponent<Psd2UIFormConverter>();
            if (converter == null) return null;
            if (string.IsNullOrEmpty(psd)) return converter;

            string a = Normalize(psd);
            string b = Normalize(converter.PsdAssetName);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? converter : null;
        }

        private static string EditorPrefabPath(string psd)
        {
            if (string.IsNullOrEmpty(psd)) return null;
            string dir = Path.GetDirectoryName(psd);
            string name = Path.GetFileNameWithoutExtension(psd);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return null;
            return Path.Combine(dir, name + "_UIFormEditor.prefab").Replace("\\", "/");
        }

        private static string Normalize(string path)
            => string.IsNullOrEmpty(path) ? string.Empty : path.Replace("\\", "/");

        private static string ResultPath(string id) => Path.Combine(_dir, "result-" + id + ".json");

        private static void WriteResult()
        {
            if (_result == null) return;
            try
            {
                WriteJsonAtomic(ResultPath(_result.id), JsonUtility.ToJson(_result, true));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Psd2UIForm] 写回结果失败: " + ex.Message);
            }
        }

        private static void WriteHeartbeat()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var beat = new BridgeHeartbeat
            {
                bridge = "psd2ui",
                protocol = Protocol,
                unityVersion = Application.unityVersion,
                projectPath = Directory.GetParent(Application.dataPath).FullName.Replace("\\", "/"),
                compiling = EditorApplication.isCompiling,
                updating = EditorApplication.isUpdating,
                busy = _command != null,
                currentCommand = _command != null ? _command.id : string.Empty,
                openPrefab = stage != null ? Normalize(stage.assetPath) : string.Empty,
                time = DateTime.UtcNow.ToString("o")
            };
            try
            {
                WriteJsonAtomic(Path.Combine(_dir, "heartbeat.json"), JsonUtility.ToJson(beat, true));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Psd2UIForm] 写心跳失败: " + ex.Message);
            }
        }

        private static string ReadTextShared(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        private static void WriteJsonAtomic(string path, string json)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, json, new System.Text.UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        // ---------------------------------------------------------------- 数据模型

        [Serializable]
        internal class BridgeCommand
        {
            public string id;
            public string psd;
            public string[] steps;
            public BridgeOptions options;
            public BridgeDecisions decisions;
        }

        [Serializable]
        internal class BridgeOptions
        {
            public bool dryRun;
            public string overwrite;
            public bool cocosCrop;
        }

        [Serializable]
        internal class BridgeDecisions
        {
            public string[] reuse;
            public string[] slice;
        }

        [Serializable]
        internal class BridgeResult
        {
            public string id;
            public int protocol;
            public string state;
            public string error;
            public string unityVersion;
            public BridgeStep[] steps;
        }

        [Serializable]
        internal class BridgeStep
        {
            public string name;
            public bool ok;
            public string error;
            public BridgeReuse reuse;
            public BridgeSlice slice;
            public BridgeDiagnostics diag;
        }

        [Serializable]
        internal class BridgeDiagnostics
        {
            public string psdName;
            public bool psdInstanceLoaded;
            public bool jsonInstanceNull;
            public int nodeCount;
            public int boundNodes;
            public int exportableNodes;
            public int aiTargets;
            public BridgeSample[] samples;
            public BridgeBucket[] buckets;
            public BridgeBorder[] borders;
        }

        [Serializable]
        internal class BridgeBucket
        {
            public string size;
            public int count;
            public string[] nodes;
            public string[] hashes;
        }

        [Serializable]
        internal class BridgeBorder
        {
            public string node;
            public int width;
            public int height;
            public int left;
            public int bottom;
            public int right;
            public int top;
            public string note;
        }

        [Serializable]
        internal class BridgeSample
        {
            public string node;
            public bool rendered;
            public int width;
            public int height;
            public string note;
        }

        [Serializable]
        internal class BridgeReuse
        {
            public int groups;
            public int redundant;
            public BridgeReuseItem[] items;
        }

        [Serializable]
        internal class BridgeReuseItem
        {
            public string node;
            public string target;
            public int width;
            public int height;
            public string warning;
        }

        [Serializable]
        internal class BridgeSlice
        {
            public int candidates;
            public BridgeSliceItem[] items;
        }

        [Serializable]
        internal class BridgeSliceItem
        {
            public string node;
            public int width;
            public int height;
            public int left;
            public int bottom;
            public int right;
            public int top;
            public int centerWidth;
            public int centerHeight;
            public string note;
        }

        [Serializable]
        internal class BridgeHeartbeat
        {
            public string bridge;
            public int protocol;
            public string unityVersion;
            public string projectPath;
            public bool compiling;
            public bool updating;
            public bool busy;
            public string currentCommand;
            public string openPrefab;
            public string time;
        }
    }
}
#endif
