#nullable enable

using Cysharp.Threading.Tasks;
using MajdataViewX.Base;
using MajdataViewX.Notes;
using MajdataViewX.Notes.SlideUtils;
using MajdataViewX.Types.MajSetting;
using MajdataViewX.Types.Protocol;
using Cimai;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using MajdataViewX.Types.Enums;
using UnityEngine;
using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    public class PlayManager : MonoBehaviour
    {
        public static ViewStatus State { get; private set; } = ViewStatus.Idle;
        public static string ErrMsg { get; private set; } = string.Empty;
        public static double Position => _timeProvider?.AudioTime ?? 0;


        private static Thread? _audioManagerThread;
        private static int _audioManagerThreadRunning;

        private static MajViewSetting _setting = new();
        private static float _currentOffset;
        private static string? _currentTitle;
        private static SimaiChart? _chart;

        private SpriteRenderer _bgCover = null!;
        private SpriteRenderer _bgOutsideCover = null!;
        private GameObject _canvasButtons = null!;

        private void Awake()
        {
            _playManager = this;
        }

        // 这里是游戏内部的东西的启动初始化
        private void Start()
        {
            _bgCover = GameObject.Find("BgCover").GetComponent<SpriteRenderer>();
            _bgOutsideCover = GameObject.Find("BgOutsideCover").GetComponent<SpriteRenderer>();
            _canvasButtons = GameObject.Find("CanvasButtons");

            _ = new AudioManager();
            Volatile.Write(ref _audioManagerThreadRunning, 1);
            _audioManagerThread = new Thread(() =>
            {
                while (Volatile.Read(ref _audioManagerThreadRunning) != 0)
                {
                    _audioManager.OnUpdate();
                    Thread.Sleep(1);
                }
            })
            {
                IsBackground = true,
                Name = "Majdata SFX Trigger",
                Priority = System.Threading.ThreadPriority.AboveNormal,
            };
            _audioManagerThread.Start();

            MajBurst.__DataSS.Data = new MajBurstData
            {
                TimeData = new(),
                InputData = new(),
                GlobalRandom = new((uint)"MajdataX".GetHashCode()),
            };
            //MajBurst.TimeData.Init();
            MajBurst.InputData.Init();

            _ = new InputManager();

            // 默认渲染参数。收到 Options 之前 TapSpeed / TouchSpeed 不能是 0
            // 不然 SeeOnlyUpdate 会尝试在前几帧绘制所有 note
            NoteHelper.NoteSettingsSS.Data = new()
            {
                AutoPlayMode = AutoPlayMode.Enable,
                TapSpeed = (float)(107.25 / (71.4184491 * Mathf.Pow(7.5f + 0.9975f, -0.985558604f))),
                TouchSpeed = 7.5f,
                LegacySlideLayer = false,
                SmoothSlideAnime = false,
                MineAutoSlide = true,
            };

            SlideTableNeo.InitializeStandardSlideTable();
        }

        private bool CheckIsLoaded() => _audioManager.IsTrackLoaded &&
                                        _bgManager.IsCoverLoaded &&
                                        _bgManager.IsVideoLoaded;

        public async UniTask<bool> LoadAsync(string audioPath, string bgPath, string? pvPath)
        {
            while (State is ViewStatus.Busy)
                await UniTask.Yield();

            // 换曲后背景会重建：按“回封面”的方式停，不先闪一下暂停帧。
            if (State is ViewStatus.Playing)
                await PauseCoreAsync(showPausedPvFrame: false);
            
            State = ViewStatus.Busy;

            try
            {
                await UniTask.SwitchToMainThread();

                // PV 偏移属于谱面（&pv_offset command），只由 ParseAsync 写入；媒体装载不能清它。
                // 重载同一首歌时 Simai 可能先于 Files 到达，这里清零会让 offset 再也写不回来。
                // 真正“没有谱面”的卸载路径见 UnloadAsync。

                //audio
                _audioManager.LoadTrack(audioPath);

                //bg
                if (File.Exists(bgPath))
                {
                    _bgManager.HasCover = true;
                    _bgManager.LoadCover(bgPath);
                }
                else
                {
                    _bgManager.HasCover = false;
                }

                // 换曲后先回到封面：上一首的暂停帧不能留在屏幕上；有 PV 时预载完成后再由视频层接管。
                _bgManager.EndPausePresentation();

                //video
                if (pvPath is not null && File.Exists(pvPath))
                {
                    _bgManager.HasVideo = true;
                    _bgManager.LoadVideo(pvPath);
                }
                else
                {
                    _bgManager.HasVideo = false;
                }

                State = ViewStatus.Loaded;
                return true;
            }
            catch (Exception ex)
            {
                ErrMsg = ex.ToString();
                State = ViewStatus.Error;
                return false;
            }
        }

        public void Setting(MajViewSetting setting, MajVolumeSetting volumeSetting)
        {
            _setting = setting;

            NoteHelper.NoteSettingsSS.Data = new NoteSettings()
            {
                AutoPlayMode = _setting.AutoMode,
                // tap 像素速度：Option = round(100·x + 100)，360px 走 240000/Option ms，
                // 即 150·(x+1) px/s；本工程 100px/单位，故内部速度为 1.5·(x+1) 单位/秒。
                TapSpeed = 1.5f * (_setting.TapSpeed + 1f),
                TouchSpeed = _setting.TouchSpeed,
                LegacySlideLayer = _setting.LegacySlideLayer,
                SmoothSlideAnime = _setting.SmoothSlideAnime,
                MineAutoSlide = _setting.MineAutoSlide,
            };
            //audio
            _audioManager.Setting(setting.GlobalAudioOffset, volumeSetting);
            //simulate
            _inputManager.ShowHand = _setting.ShowHand;
            //counter
            _objectCounter.Setting(_setting.ComboStatusType, _setting.UIType);
            //bg
            _bgCover.color = new Color(0f, 0f, 0f, _setting.BackgroundDim);
            _bgOutsideCover.color = new Color(0f, 0f, 0f, _setting.BackgroundOutsideDim);
            _bgManager.FullScreenBg = _setting.ResizeBg;
        }

        public async UniTask<bool> ParseAsync(
            string? chartText,
            float offset,
            string title,
            string artist,
            string level,
            string designer,
            int difficulty)
        {
            while (State is ViewStatus.Busy)
                await UniTask.Yield();

            var previousState = State;
            State = ViewStatus.Busy;

            var pvOffset = ReadPvOffset(chartText);
            _bgManager.PvOffset = pvOffset;

            var source = Encoding.UTF8.GetBytes(chartText ?? string.Empty);
            SimaiChart chart;
            unsafe
            {
                fixed (byte* sourcePtr = source)
                    chart = SimaiChart.Parse(sourcePtr, source.Length);
            }

            // 此处chart仅有传递timing/note数据的作用
            _chart?.Dispose();
            _chart = chart;

            _currentOffset = offset;
            _currentTitle = title;
            _timeProvider.SetOffset(offset);
            
            //answer
            _audioManager.NoteOffset = offset;
            // TODO: MajProtocol 2.0 的 SimaiRequest 没有 clock_count 字段，这里先固定为 4，
            // 之后改为从 Simai 内容的 &clock_count 指令解析。
            _audioManager.GenerateAnswerSFX(chart, 4);

            //counter
            _objectCounter.ResetLoaded();
            _objectCounter.CountNoteSum(chart);
            _objectCounter.ReportMeterBpm(chartText.AsSpan(), chart.Timings);

            await _dataLoader.Load(chart, title, artist, level, designer, difficulty);

            State = previousState;
            return true;
        }

        /// <summary>读取 content 里的 &amp;pv_offset command；Cimai 会忽略 command 行。</summary>
        private static float ReadPvOffset(string? content)
        {
            if (string.IsNullOrEmpty(content) || content.IndexOf('&') < 0)
            {
                return 0f;
            }

            foreach (var line in content.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] != '&')
                {
                    continue;
                }

                var body = trimmed.Substring(1);
                var separator = body.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = body.Substring(0, separator).Trim();
                if (!key.Equals("pv_offset", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = body.Substring(separator + 1).Trim();
                if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                    !float.IsNaN(parsed) && !float.IsInfinity(parsed))
                {
                    return parsed;
                }

                Debug.LogWarning($"[PvOffset] Invalid pv_offset command: '{value}'");
                return 0f;
            }

            return 0f;
        }

        public async UniTask<bool> PlayAsync(PlaybackMode playmode, double startAt, float speed)
        {
            while (State is ViewStatus.Busy)
                await UniTask.Yield();

            if (State is not (ViewStatus.Loaded or ViewStatus.Paused))
                return false;

            // metadata 与谱面装载都在 Parse 阶段完成，这里只管启动。
            State = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                var ignoreOffset = startAt - _currentOffset;

                //bg
                _bgManager.Show();
                //sfx
                _audioManager.ResetAnswerSFX(ignoreOffset);
                //counter
                _objectCounter.ResetCur();
                _objectCounter.CountIgnoreNoteCountAsync(_chart, ignoreOffset);
                //notes
                //MajBurst.InputData.ResetState(); in ResetLoadedNote
                _noteManager.ResetState(); //reset DJAuto hands (PlayUpdateJob is still running when IsStart==false)
                _noteManager.ResetLoadedNote(ignoreOffset);
                _noteManager.ResetLoadedPlay(ignoreOffset);

                switch (playmode)
                {
                    case PlaybackMode.Normal:
                        _allPerfectManager.enabled = false;

                        _timeProvider.SetStartTime(startAt, speed, playmode);
                        _audioManager.PlayTrack();
                        break;
                    case PlaybackMode.IncludeOp:
                        _allPerfectManager.enabled = true;

                        _bgManager.PlaySongDetail();
                        _audioManager.noteSfxPlaybackRequests[AudioManager.TRACK_START] = true; //track_start

                        _timeProvider.SetStartTime(startAt, speed, playmode);
                        _audioManager.PlayTrack();
                        break;
                    case PlaybackMode.Record:
                        var recordPath = MajEnv.RecordingDirectory;
                        Directory.CreateDirectory(recordPath);

                        _canvasButtons.SetActive(false);
                        _allPerfectManager.enabled = true;

                        _bgManager.PlaySongDetail();
                        // 文件名直接用曲名，重名时覆盖上一份
                        _screenRecorder.StartRecording(recordPath, _currentTitle,
                            _setting.OutputFps, _setting.ExportQuality,
                            () =>
                            {
                                _timeProvider.SetStartTime(startAt, speed, playmode, _setting.OutputFps);
                            }).ContinueWith(() =>
                        {
                            _canvasButtons.SetActive(true);
                            State = ViewStatus.Loaded;
                        }).Forget();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(playmode), playmode, null);
                }

                State = ViewStatus.Playing;
                return true;
            }
            catch (Exception ex)
            {
                ErrMsg = ex.ToString();
                State = ViewStatus.Error;
                return false;
            }
        }

        public UniTask<bool> PauseAsync() => PauseCoreAsync(showPausedPvFrame: true);

        /// <summary>
        /// 停止播放的共用实现。
        /// </summary>
        /// <param name="showPausedPvFrame">
        /// true 表示按暂停呈现（有 PV 时停在暂停帧）；换曲/卸载传 false，直接回封面，
        /// 避免先发起一次马上就会被丢弃的暂停帧定位。
        /// </param>
        private async UniTask<bool> PauseCoreAsync(bool showPausedPvFrame)
        {
            while (State is ViewStatus.Busy)
                await UniTask.Yield();

            if (State is not ViewStatus.Playing)
                return false;

            State = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                _screenRecorder.StopRecording();
                await UniTask.Yield();

                _timeProvider.ResetState();
                _audioManager.ResetState();
                if (showPausedPvFrame)
                {
                    _bgManager.ResetState();
                }
                else
                {
                    _bgManager.ResetStateToCover();
                }

                _effectManager.ResetState();
                _allPerfectManager.ResetState();

                State = CheckIsLoaded() ? ViewStatus.Loaded : ViewStatus.Idle;
                return true;
            }
            catch (Exception ex)
            {
                ErrMsg = ex.ToString();
                State = ViewStatus.Error;
                return false;
            }
        }

        public async UniTask<bool> UnloadAsync()
        {
            while (State is ViewStatus.Busy)
                await UniTask.Yield();

            if (State is ViewStatus.Playing or ViewStatus.Paused)
            {
                if (!await PauseCoreAsync(showPausedPvFrame: false)) return false;
            }

            State = ViewStatus.Busy;
            try
            {
                await UniTask.SwitchToMainThread();

                _chart?.Dispose();
                _chart = null;
                _currentOffset = 0;
                _currentTitle = null;
                // 卸载是唯一“不再有谱面”的时机，PV 偏移在这里复位；换曲/重载交给下一次 Parse。
                _bgManager.PvOffset = 0f;
                // 卸载后不再保留暂停帧，回到封面。
                _bgManager.EndPausePresentation();

                _objectCounter.ResetLoaded();

                State = ViewStatus.Idle;
                return true;
            }
            catch (Exception ex)
            {
                ErrMsg = ex.ToString();
                State = ViewStatus.Error;
                return false;
            }
        }


        private void OnDestroy()
        {
            _chart?.Dispose();
            _chart = null;
            Volatile.Write(ref _audioManagerThreadRunning, 0);
            if (_audioManagerThread is { IsAlive: true } &&
                _audioManagerThread != Thread.CurrentThread)
            {
                _audioManagerThread.Join();
            }
            _audioManagerThread = null;

            _audioManager.OnDestroy();
            _inputManager.OnDestroy();
            MajBurst.InputData.Dispose();
        }
    }
}