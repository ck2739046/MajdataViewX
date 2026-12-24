#nullable enable


using MajdataViewX.Utils;
using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using MajdataPlay.FFmpeg;
using UnityEngine;
using UnityEngine.UI;

using static MajdataViewX.Base.MajCtx;

namespace MajdataViewX.Managers
{
    /// <summary>
    /// Background管理全链路非常简单：Load->Show
    /// Load不必说了，Show的时候会根据存在与否显示视频/图片
    /// Show分成ShowRenderer和Show本体两个部分，它们被安排在了
    /// Show本体部分中的正确位置，而不需要另外调用。
    /// </summary>
    public class BgManager : MonoBehaviour
    {
        [SerializeField]
        private Sprite bgDummy = null!;
        [SerializeField]
        private Sprite defaultBg = null!;

        [SerializeField]
        private Material fullscreenBgMaterial = null!;
        [SerializeField]
        private Material circledBgMaterial = null!;
        private static readonly int RadiusID = Shader.PropertyToID("_Radius");

        private RawImage _jacketImage = null!;
        private GameObject _songDetail = null!;
        private static readonly int ShowHash = Animator.StringToHash("show");
        private Animator _songDetailAnim = null!;
        
        /// <summary>Cover layer shown while no video frame is available.</summary>
        [SerializeField]
        private Image coverRenderer = null!;
        private Sprite? _cover;
        private Vector3 _coverDefaultScale;
        private Vector2 _coverDefaultSize;
        
        /// <summary>Video layer that receives the player output.</summary>
        [SerializeField]
        private RawImage videoRenderer = null!;
        private FFmpegVideoPlayer _videoPlayer = null!;
        private Func<double> _videoClock = null!;
        public bool FullScreenBg { get; set; }

        private float _pvOffset;
        private bool _waitingForPvOffset;
        private int _presentationVersion;
        /// <summary>暂停期间是否由 PV 帧接管背景。</summary>
        private bool _showingPausedPvFrame;
        /// <summary>
        /// 暂停期间最近一次请求定位的 PV 帧号；null 表示还没定位过。
        /// 编辑拖动播放位置或修改 PV 偏移后，Update 会在帧号变化时重新 seek。
        /// </summary>
        private long? _pausedFrameIndex;

        /// <summary>PV 相对音频的偏移（秒）；正值让视频延后。</summary>
        public float PvOffset
        {
            get => Volatile.Read(ref _pvOffset);
            set
            {
                var normalized = float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
                Volatile.Write(ref _pvOffset, normalized);
            }
        }
        private const float FULLSCREEN_SCALE_X = 1.777f;
        private const int VIDEO_LOAD_TIMEOUT_SECONDS = 15;
        /// <summary>Invalidates pending video loads so a newer background, or none, owns the display.</summary>
        private int _videoLoadVersion;

        
        public bool HasCover { get; set; }
        public bool HasVideo { get; set; }
        public bool IsCoverLoaded => !HasCover || _cover != null;
        public bool IsVideoLoaded => !HasVideo || _videoPlayer.IsPrepared;

        private void Awake()
        {
            _bgManager = this;
        }

        private void Start()
        {
            _jacketImage = GameObject.Find("Jacket").GetComponent<RawImage>();
            _songDetail = GameObject.Find("CanvasSongDetail");
            _songDetail.SetActive(false);
            _songDetailAnim = _songDetail.GetComponent<Animator>();
            
            _coverDefaultScale = coverRenderer.transform.localScale;
            _coverDefaultSize = coverRenderer.rectTransform.sizeDelta;
            
            _videoPlayer = GetComponent<FFmpegVideoPlayer>();
            _videoPlayer.TextureChanged += OnVideoTextureChanged;
            _videoPlayer.ErrorReceived += OnVideoError;
            _videoClock = GetPvTime;

            ShowCover();
        }

        /// <summary>音频时间换算成 PV 时间；负值统一停在视频第 0 帧。</summary>
        private double GetPvTime() => Math.Max(0d, _timeProvider.AudioTime - PvOffset);

        /// <summary>视频时钟：主线程每帧更新的 AudioTime，解码线程读它不会碰 Unity API。</summary>

        private void Update()
        {
            // 离线导出里游戏时间按帧推进、与墙钟脱钩，让播放器跟着游戏时间走；
            // 否则只能靠 PlaybackRate 追按墙钟推进的视频，误差一大就被压到 1/16，画面像停住。
            var offline = Time.captureFramerate != 0;
            _videoPlayer.MediaClock = offline ? _videoClock : null;

            if (_showingPausedPvFrame)
            {
                ShowPausedPvFrame(interruptPendingSeek: false);
                return;
            }

            if (!_timeProvider.IsStart)
            {
                return;
            }

            if (_waitingForPvOffset)
            {
                if (_timeProvider.AudioTime <= PvOffset)
                {
                    return;
                }

                _waitingForPvOffset = false;
                StartWaitingVideoAsync(_presentationVersion).Forget();
                return;
            }

            if (_timeProvider.AudioTime < 0)
            {
                return;
            }

            var delta = (float)(_videoPlayer.TimeSeconds - GetPvTime());
            // 录制时位置已由游戏时间推进，基准倍率是 1；闭环保留，用来吸收素材偏移与解码滞后。
            var speed = offline ? 1f : _timeProvider.CurrentSpeed;
            SetPlaybackRate(delta switch
            {
                < -0.1f => speed + 0.2f,
                > 0.1f => speed - 0.2f,
                _ => speed
            });
        }
        
        private void SetPlaybackRate(float rate)
        {
            var clamped = Mathf.Clamp(float.IsNaN(rate) ? 1f : rate, 0.0625f, 16f);
            if (!Mathf.Approximately(clamped, _videoPlayer.PlaybackRate))
            {
                _videoPlayer.PlaybackRate = clamped;
            }
        }

        
        
        
        public void PlaySongDetail()
        {
            _songDetail.SetActive(true);
            _songDetailAnim.SetTrigger(ShowHash);
        }

        
        
        
        public void LoadCover(string path)
        {
            DestroyLoadedCover();
            _cover = TexLoader.LoadSprite(path);
        }

        /// <summary>进入暂停帧展示；下一次定位从"未定位"状态开始。</summary>
        private void EnterPausedPvFrame()
        {
            _showingPausedPvFrame = true;
            _pausedFrameIndex = null;
        }

        /// <summary>结束暂停帧展示；播放、换曲或卸载后由正常的展示流程接管。</summary>
        private void LeavePausedPvFrame()
        {
            _showingPausedPvFrame = false;
            _pausedFrameIndex = null;
        }

        /// <summary>
        /// 结束暂停帧展示并回到封面；换曲或卸载后由调用方决定何时再切回 PV。
        /// </summary>
        public void EndPausePresentation()
        {
            LeavePausedPvFrame();
            ShowCover();
        }

        private void DestroyLoadedCover()
        {
            if (_cover == null)
            {
                return;
            }

            if (_cover.texture != null)
            {
                Destroy(_cover.texture);
            }

            Destroy(_cover);
            _cover = null;
        }

        /// <summary>Brings the cover layer back with its Inspector layout and invalidates pending video loads.</summary>
        private void ShowCoverRenderer()
        {
            ++_presentationVersion;
            _waitingForPvOffset = false;
            ++_videoLoadVersion;
            ShowCoverLayout();
        }

        /// <summary>暂停预载期间显示封面，但保留尚在进行的视频预载，好在完成后补上暂停帧。</summary>
        private void ShowCoverRendererWhileVideoLoading()
        {
            ++_presentationVersion;
            _waitingForPvOffset = false;
            ShowCoverLayout();
        }

        private void ShowCoverLayout()
        {
            coverRenderer.enabled = true;
            videoRenderer.enabled = false;

            coverRenderer.sprite = defaultBg;
            coverRenderer.transform.localScale = _coverDefaultScale;
            coverRenderer.rectTransform.sizeDelta = _coverDefaultSize;
        }
        
        private void ShowCover()
        {
            ShowCoverRenderer();
            ShowCoverContent();
        }

        /// <summary>暂停预载期间显示封面，预载完成后由视频层补上暂停帧。</summary>
        private void ShowCoverWhileVideoLoading()
        {
            ShowCoverRendererWhileVideoLoading();
            ShowCoverContent();
        }

        private void ShowCoverContent()
        {
            SetBackgroundMaterial(circledBgMaterial);
            if (_cover == null || !HasCover)
            {
                _jacketImage.texture = bgDummy.texture;
                return;
            }

            _jacketImage.texture = _cover.texture;
            coverRenderer.sprite = _cover;
            var texture = _cover.texture;
            var scale = 1140f / texture.width;
            coverRenderer.rectTransform.sizeDelta = new(texture.width, texture.height);
            coverRenderer.transform.localScale = new(scale, scale, scale);
        }
        
        
        

        public void LoadVideo(string path)
        {
            ++_presentationVersion;
            _waitingForPvOffset = false;
            // 新素材对应新的时间轴，旧暂停位置不再有效。
            LeavePausedPvFrame();
            var loadVersion = _videoLoadVersion;
            LoadVideoAsync(path, loadVersion).Forget();
        }
        private async UniTaskVoid LoadVideoAsync(string path, int loadVersion)
        {
            try
            {
                // Preload presents the first frame without advancing the playback clock.
                await _videoPlayer.PreloadAsync(path).AsUniTask()
                    .Timeout(TimeSpan.FromSeconds(VIDEO_LOAD_TIMEOUT_SECONDS), DelayType.Realtime);
                if (loadVersion != _videoLoadVersion)
                {
                    return;
                }

                // 背景视频每轮都要按曲子时间定位，不可 seek 的素材在这里就当加载失败。
                if (!_videoPlayer.IsSeekable)
                {
                    throw new NotSupportedException($"Background video is not seekable: {path}");
                }

                // The first frame exists now, so the video layer can take over from the cover.
                // 预载期间已经暂停：直接定位到暂停帧，而不是停在预载出的第 0 帧。
                if (_showingPausedPvFrame && CanShowPausedPvFrame)
                {
                    ShowPausedPvFrameOnVideo(interruptPendingSeek: false);
                }
                else
                {
                    ShowVideoRenderer();
                }
            }
            catch (Exception e)
            {
                // A newer load, a picture change, or destruction owns the background now.
                if (loadVersion != _videoLoadVersion)
                {
                    return;
                }

                if (e is TimeoutException)
                {
                    Debug.LogError($"Background video preload timed out after {VIDEO_LOAD_TIMEOUT_SECONDS} s: {path}");
                }
                else
                {
                    Debug.LogException(e);
                }

                ShowCover();
            }
        }

        // 我们无需接管video player的close/destroy
        
        /// <summary>Switches the display to the video layer and fits the current frame.</summary>
        private void ShowVideoRenderer()
        {
            ApplyVideoFit();
            coverRenderer.enabled = false;
            videoRenderer.enabled = true;
        }

        /// <summary>Plays the loaded video in sync with the chart clock once the audio has started.</summary>
        private void ShowVideo()
        {
            if (!HasVideo)
            {
                return;
            }

            var loadVersion = _videoLoadVersion;
            ShowVideoAsync(loadVersion, _presentationVersion).Forget();
        }

        /// <summary>Waits for the chart clock, then starts playback at the offset-adjusted position.</summary>
        /// <param name="loadVersion">The load generation captured when the video was shown.</param>
        /// <param name="presentationVersion">The show generation; stale awaits must not touch the player.</param>
        private async UniTaskVoid ShowVideoAsync(int loadVersion, int presentationVersion)
        {
            try
            {
                // LoadVideo usually preloaded already; prepare again as a fallback for direct calls.
                if (!_videoPlayer.IsPrepared)
                {
                    await _videoPlayer.PrepareAsync();
                }

                // A failed load or a newer background owns the display now.
                if (loadVersion != _videoLoadVersion || !_videoPlayer.IsPrepared)
                {
                    return;
                }

                if (_showingPausedPvFrame)
                {
                    if (!CanShowPausedPvFrame)
                    {
                        ShowCover();
                        return;
                    }

                    // 预载/补预载期间已经暂停：视频就绪后直接回到暂停帧，而不是开始播放。
                    ShowPausedPvFrameOnVideo(interruptPendingSeek: false);
                    return;
                }

                if (presentationVersion != _presentationVersion)
                {
                    return;
                }

                ShowVideoRenderer();

                var token = this.GetCancellationTokenOnDestroy();
                // AudioTime 在播放开始前是从共享内存读到的上一次播放的位置，不能拿它当本次起点去 seek；
                // 必须等到本次播放真正开始（IsStart）。
                while (!_timeProvider.IsStart)
                {
                    await UniTask.WaitForEndOfFrame(token);
                    if (loadVersion != _videoLoadVersion ||
                        presentationVersion != _presentationVersion)
                    {
                        return;
                    }
                }

                if (_timeProvider.AudioTime <= PvOffset)
                {
                    // 正 offset 还没到：停在第 0 帧，交给 Update 在越过 offset 后启动。
                    _waitingForPvOffset = true;
                    _videoPlayer.Pause();
                    await _videoPlayer.SeekAsync(0);
                    return;
                }

                await _videoPlayer.SeekAsync(GetPvTime());
                if (loadVersion != _videoLoadVersion ||
                    presentationVersion != _presentationVersion ||
                    !_timeProvider.IsStart)
                {
                    return;
                }

                _videoPlayer.Play();
            }
            catch (OperationCanceledException)
            {
                // The scene was left before the chart clock or the seek finished.
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowCover();
            }
        }

        /// <summary>Starts the PV after a positive offset has elapsed.</summary>
        private async UniTaskVoid StartWaitingVideoAsync(int presentationVersion)
        {
            try
            {
                if (!_videoPlayer.IsPrepared)
                {
                    return;
                }

                await _videoPlayer.SeekAsync(GetPvTime());
                if (presentationVersion != _presentationVersion ||
                    !_timeProvider.IsStart ||
                    !_videoPlayer.IsPrepared)
                {
                    return;
                }

                _videoPlayer.Play();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowCover();
            }
        }
        
        /// <summary>暂停帧能否由 PV 呈现：有 PV 且播放器已预载、可 seek。</summary>
        private bool CanShowPausedPvFrame =>
            HasVideo && _videoPlayer.IsPrepared && _videoPlayer.IsSeekable;

        /// <summary>
        /// 暂停期间让 PV 跟随编辑器的播放位置与 PV 偏移：暂停中 TimeProvider 每帧从共享内存读
        /// 播放头，导致 NoteTime 随拖动变化；这里用同一个 AudioTime 换算出目标帧并重新定位。
        /// </summary>
        /// <param name="interruptPendingSeek">
        /// 为 false 时等上一次定位完成再追最新位置，避免拖动中连续取消导致一帧都出不来；
        /// 暂停瞬间传 true，直接打断仍在进行的定位，立刻停在暂停帧上。
        /// </param>
        private void ShowPausedPvFrame(bool interruptPendingSeek)
        {
            if (!_showingPausedPvFrame || !CanShowPausedPvFrame)
            {
                return;
            }

            if (!interruptPendingSeek && _videoPlayer.State == VideoPlaybackState.Seeking)
            {
                return;
            }

            var target = GetPvTime();
            if (double.IsNaN(target) || double.IsInfinity(target))
            {
                return;
            }

            var frameIndex = GetPvFrameIndex(target);
            if (_pausedFrameIndex == frameIndex)
            {
                return;
            }

            _pausedFrameIndex = frameIndex;
            SeekPausedFrameAsync(target).Forget();
        }

        /// <summary>切到视频层并停在暂停帧；只在暂停展示中使用。</summary>
        private void ShowPausedPvFrameOnVideo(bool interruptPendingSeek)
        {
            ShowVideoRenderer();
            ShowPausedPvFrame(interruptPendingSeek);
        }

        /// <summary>目标 PV 位置所属的视频帧号；帧率未知时按 60fps 处理。</summary>
        private long GetPvFrameIndex(double pvTime)
        {
            var frameRate = _videoPlayer.FrameRate;
            if (double.IsNaN(frameRate) || double.IsInfinity(frameRate) || frameRate <= 0)
            {
                frameRate = 60;
            }

            return (long)Math.Floor(pvTime * frameRate);
        }

        /// <summary>把暂停中的 PV 定位到给定位置；seek 完成后播放器保持暂停。</summary>
        /// <param name="seconds">目标 PV 位置（秒）。</param>
        private async UniTaskVoid SeekPausedFrameAsync(double seconds)
        {
            try
            {
                // 暂停时强制重定位、恢复播放或换曲会取消在途 seek，旧请求在这里以 OperationCanceledException 结束。
                await _videoPlayer.SeekAsync(seconds);
            }
            catch (OperationCanceledException)
            {
                // 更新的暂停帧定位已经接手。
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowCover();
            }
        }
        
        private void ApplyVideoFit()
        {
            var width = _videoPlayer.Width;
            var height = _videoPlayer.Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            var aspect = (float)height / width;
            if (FullScreenBg)
            {
                videoRenderer.transform.localScale = new(FULLSCREEN_SCALE_X, FULLSCREEN_SCALE_X * aspect, FULLSCREEN_SCALE_X);
                SetBackgroundMaterial(fullscreenBgMaterial);
                return;
            }

            // The placeholder size comes from the Inspector, so it stays the single source.
            var rect = videoRenderer.rectTransform.rect;
            // lossyScale 含上一次写入的 localScale，直接相乘会让每次适配都再乘一遍缩放（越算越偏），这里把它除掉。
            var localY = Mathf.Abs(videoRenderer.transform.localScale.y);
            var parentScaleY = videoRenderer.transform.lossyScale.y / Mathf.Max(localY, 1e-6f);
            var worldHeight = rect.height * parentScaleY;
            var circleDiameter = circledBgMaterial.GetFloat(RadiusID) * 2f;
            var fitScale = circleDiameter / (worldHeight * Mathf.Max(1f, aspect));
            SetBackgroundMaterial(circledBgMaterial);

            // localScale is written last so the measurement above reads the unscaled rect.
            videoRenderer.transform.localScale = new Vector3(fitScale, fitScale * aspect, fitScale);
        }



        public void Show()
        {
            ++_presentationVersion;
            // 开始本轮播放后由播放同步接管，暂停帧不再随位置/偏移改写。
            LeavePausedPvFrame();
            if (HasVideo)
            {
                ShowVideo();
            }
            else
            {
                ShowCover();
            }
        }

        
        

        /// <summary>Shows each new video frame on the video layer.</summary>
        /// <param name="player">The player that presented the frame.</param>
        /// <param name="texture">The new output texture, or null when the video closed.</param>
        private void OnVideoTextureChanged(FFmpegVideoPlayer player, Texture? texture)
        {
            videoRenderer.texture = texture!;
            videoRenderer.enabled = texture != null && !coverRenderer.enabled;
        }
        /// <summary>Restores the cover when playback fails after the first frame was shown.</summary>
        /// <param name="player">The player that reported the error.</param>
        /// <param name="error">The reported error message.</param>
        private void OnVideoError(FFmpegVideoPlayer player, string error) => ShowCover();
        
        /// <summary>Assigns one material to both background layers so they stay visually identical.</summary>
        /// <param name="material">The material to show; its own instance is not cloned.</param>
        private void SetBackgroundMaterial(Material material)
        {
            coverRenderer.material = material;
            videoRenderer.material = material;
        }

        /// <summary>
        /// 停止播放并把背景停在暂停位置：有 PV 时显示当前播放位置对应的 PV 帧，否则回落到封面。
        /// </summary>
        public void ResetState() => ResetStateCore(showPausedPvFrame: true);

        /// <summary>停止播放并回到封面；用于随后会重建背景的换曲/卸载，不再闪一下暂停帧。</summary>
        public void ResetStateToCover() => ResetStateCore(showPausedPvFrame: false);

        private void ResetStateCore(bool showPausedPvFrame)
        {
            ++_presentationVersion;
            _waitingForPvOffset = false;
            if (showPausedPvFrame)
            {
                EnterPausedPvFrame();
            }
            else
            {
                LeavePausedPvFrame();
            }

            _videoPlayer.Pause();

            if (!showPausedPvFrame || !HasVideo)
            {
                ShowCover();
            }
            else if (CanShowPausedPvFrame)
            {
                // ShowVideoRenderer 按当前背景模式设置好缩放与材质，再定位到暂停帧。
                // 这里不等在途的播放定位：暂停后应立即停在暂停帧上，旧定位由新的 seek 取消。
                ShowPausedPvFrameOnVideo(interruptPendingSeek: true);
            }
            else
            {
                // 视频还在预载：先显示封面；预载完成后由视频层补上暂停帧。
                ShowCoverWhileVideoLoading();
            }

            if (_songDetail != null)
            {
                _songDetail.SetActive(false);
            }
        }

        private void OnDestroy()
        {
            ++_videoLoadVersion;
            _videoPlayer.TextureChanged -= OnVideoTextureChanged;
            _videoPlayer.ErrorReceived -= OnVideoError;
            _jacketImage.texture = null;
            DestroyLoadedCover();
        }
    }
}
