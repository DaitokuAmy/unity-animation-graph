using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityAnimationGraph {
    /// <summary>
    /// AnimationGraphSchedule を再生するランタイムプレイヤー
    /// </summary>
    public sealed class AnimationGraphPlayer {
        /// <summary>同時刻として扱う時刻差</summary>
        private const float TimeComparisonEpsilon = 0.00001f;

        /// <summary>
        /// 再生 handle の内部状態
        /// </summary>
        private enum PlayStatus {
            /// <summary>再生 handle がない状態</summary>
            None,
            /// <summary>再生中または一時停止中</summary>
            Playing,
            /// <summary>最後まで再生完了</summary>
            Completed,
            /// <summary>再生中断</summary>
            Interrupted,
        }

        /// <summary>
        /// Signal 購読解除用ハンドル
        /// </summary>
        private sealed class SignalSubscription : IDisposable {
            private AnimationGraphPlayer _player;
            private readonly Type _signalType;
            private readonly Action<Signal, IAnimationGraphContext> _callback;

            /// <summary>
            /// SignalSubscription を作成
            /// </summary>
            /// <param name="player">購読元 player</param>
            /// <param name="signalType">購読対象 Signal 型</param>
            /// <param name="callback">Signal 発火時に呼び出す callback</param>
            public SignalSubscription(AnimationGraphPlayer player, Type signalType, Action<Signal, IAnimationGraphContext> callback) {
                _player = player;
                _signalType = signalType;
                _callback = callback;
            }

            /// <inheritdoc/>
            public void Dispose() {
                var player = _player;
                if (player == null) {
                    return;
                }

                _player = null;
                player.RemoveSignalSubscription(_signalType, this);
            }

            /// <summary>
            /// 購読を無効化
            /// </summary>
            public void Deactivate() {
                _player = null;
            }

            /// <summary>
            /// Signal 購読者へ通知
            /// </summary>
            /// <param name="signal">通知する Signal</param>
            /// <param name="context">通知時の AnimationGraphContext</param>
            public void Invoke(Signal signal, IAnimationGraphContext context) {
                if (_player == null) {
                    return;
                }

                _callback.Invoke(signal, context);
            }
        }

        private readonly AnimationGraphScheduler _scheduler = new();
        private readonly Dictionary<Type, List<SignalSubscription>> _signalSubscriptionsByType = new();
        private readonly List<SignalSubscription> _anySignalSubscriptions = new();
        private List<ScheduledNode> _activeScheduledNodes = new();
        private List<ScheduledNode> _nextActiveScheduledNodes = new();
        private IActionNodeState[] _actionNodeStates = Array.Empty<IActionNodeState>();
        private AnimationGraphAsset _graphAsset;
        private IAnimationGraphContext _context;
        private AnimationGraphSchedule _schedule;
        private Action _playContinuation;
        private PlayStatus _playStatus;
        private AnimationGraphPlayerState _state;
        private float _currentTime;
        private bool _loop;
        private float _loopDelay;
        private float _loopDelayRemaining;
        private int _playVersion;

        /// <summary>設定中の AnimationGraphAsset</summary>
        public AnimationGraphAsset GraphAsset => _graphAsset;
        /// <summary>設定中の評価コンテキスト</summary>
        public IAnimationGraphContext Context => _context;
        /// <summary>構築済みスケジュール</summary>
        public AnimationGraphSchedule Schedule => _schedule;
        /// <summary>現在の再生状態</summary>
        public AnimationGraphPlayerState State => _state;
        /// <summary>再生中の場合は true</summary>
        public bool IsPlaying => _state == AnimationGraphPlayerState.Playing;
        /// <summary>現在時刻</summary>
        public float CurrentTime => _currentTime;
        /// <summary>スケジュール全体の長さ</summary>
        public float Duration => _schedule?.Duration ?? 0.0f;
        /// <summary>Tick の deltaTime に乗算する再生速度</summary>
        public float TimeScale { get; set; } = 1.0f;
        /// <summary>再生完了後に先頭から繰り返す場合は true</summary>
        public bool Loop {
            get => _loop;
            set => _loop = value;
        }
        /// <summary>Handle による一時停止解除後の通知</summary>
        internal event Action PlaybackResumed;

        /// <summary>Loop 間の待機時間</summary>
        public float LoopDelay {
            get => _loopDelay;
            set => _loopDelay = Mathf.Max(0.0f, value);
        }

        /// <summary>
        /// 再生する AnimationGraphAsset を設定
        /// </summary>
        /// <param name="graphAsset">再生する AnimationGraphAsset。null の場合は設定を解除</param>
        public void SetGraph(AnimationGraphAsset graphAsset) {
            var continuation = SetGraphDeferredContinuation(graphAsset);
            continuation?.Invoke();
        }

        /// <summary>
        /// 評価コンテキストを設定
        /// </summary>
        /// <param name="context">評価コンテキスト</param>
        public void SetContext(IAnimationGraphContext context) {
            if (context == null) {
                throw new ArgumentNullException(nameof(context));
            }

            var continuation = CompleteCurrentPlayWithoutInvokingContinuation(PlayStatus.Interrupted);
            _context = context;
            _schedule = null;
            _currentTime = 0.0f;
            _loopDelayRemaining = 0.0f;
            _state = AnimationGraphPlayerState.Stopped;
            ClearActiveNodes();
            continuation?.Invoke();
        }

        /// <summary>
        /// スケジュールを再構築
        /// </summary>
        /// <param name="overrideSeed">グラフのシードを一時的に上書きする値</param>
        public void RebuildSchedule(int? overrideSeed = null) {
            EnsureReady();
            _scheduler.SetGraph(_graphAsset);
            var schedule = _scheduler.BuildSchedule(_context, overrideSeed);
            if (_state == AnimationGraphPlayerState.Playing) {
                CancelActiveNodes();
            }
            else {
                ClearActiveNodes();
            }

            _schedule = schedule;
            _currentTime = Mathf.Clamp(_currentTime, 0.0f, Duration);
        }

        /// <summary>
        /// Preview 再生時に復元対象として登録すべき Property を取得
        /// </summary>
        /// <returns>登録対象の Object と SerializedProperty path の一覧</returns>
        public IEnumerable<(UnityEngine.Object Target, string PropertyPath)> GetPreviewProperties() {
            EnsureSchedule();
            foreach (var scheduledNode in _schedule.Nodes) {
                var executor = (INodeExecutor)scheduledNode.Node;
                var context = scheduledNode.Context ?? _context;
                foreach (var previewProperty in executor.GetPreviewProperties(context)) {
                    yield return previewProperty;
                }
            }
        }

        /// <summary>
        /// Preview 再生中に Node が作成した一時状態を破棄
        /// </summary>
        public void CleanupPreview() {
            if (_schedule == null) {
                return;
            }

            foreach (var scheduledNode in _schedule.Nodes) {
                if (scheduledNode.Node is not IPreviewCleanupNode cleanupNode) {
                    continue;
                }

                cleanupNode.CleanupPreview(scheduledNode.Context ?? _context);
            }
        }

        /// <summary>
        /// 指定した Signal 型の発火通知を購読
        /// </summary>
        /// <param name="callback">Signal 発火時に呼び出す callback</param>
        /// <typeparam name="TSignal">購読対象の Signal 型</typeparam>
        /// <returns>購読解除に使用する disposable</returns>
        public IDisposable SubscribeSignal<TSignal>(Action<SignalContext<TSignal>> callback) where TSignal : Signal {
            if (callback == null) {
                throw new ArgumentNullException(nameof(callback));
            }

            var signalType = typeof(TSignal);
            if (!_signalSubscriptionsByType.TryGetValue(signalType, out var callbacks)) {
                callbacks = new List<SignalSubscription>();
                _signalSubscriptionsByType.Add(signalType, callbacks);
            }

            var subscription = new SignalSubscription(
                this,
                signalType,
                (signal, context) => callback(new SignalContext<TSignal>((TSignal)signal, context)));
            callbacks.Add(subscription);
            return subscription;
        }

        /// <summary>
        /// 指定した Signal 型の発火通知をハンドラーで購読
        /// </summary>
        /// <param name="handler">Signal 発火通知を処理するハンドラー</param>
        /// <typeparam name="TSignal">購読対象の Signal 型</typeparam>
        /// <returns>購読解除に使用する disposable</returns>
        public IDisposable SubscribeSignal<TSignal>(ISignalHandler<TSignal> handler) where TSignal : Signal {
            if (handler == null) {
                throw new ArgumentNullException(nameof(handler));
            }

            return SubscribeSignal<TSignal>(handler.Handle);
        }

        /// <summary>
        /// すべての Signal 型の発火通知を購読
        /// </summary>
        /// <param name="callback">Signal 発火時に呼び出す callback</param>
        /// <returns>購読解除に使用する disposable</returns>
        public IDisposable SubscribeAnySignal(Action<SignalContext> callback) {
            if (callback == null) {
                throw new ArgumentNullException(nameof(callback));
            }

            var subscription = new SignalSubscription(
                this,
                null,
                (signal, context) => callback(new SignalContext(signal, context)));
            _anySignalSubscriptions.Add(subscription);
            return subscription;
        }

        /// <summary>
        /// すべての Signal 型の発火通知をハンドラーで購読
        /// </summary>
        /// <param name="handler">Signal 発火通知を処理するハンドラー</param>
        /// <returns>購読解除に使用する disposable</returns>
        public IDisposable SubscribeAnySignal(ISignalHandler handler) {
            if (handler == null) {
                throw new ArgumentNullException(nameof(handler));
            }

            return SubscribeAnySignal(handler.Handle);
        }

        /// <summary>
        /// Signal 発火通知の購読をすべて解除
        /// </summary>
        public void ClearSignalSubscriptions() {
            foreach (var callbacks in _signalSubscriptionsByType.Values) {
                for (var i = 0; i < callbacks.Count; i++) {
                    callbacks[i].Deactivate();
                }
            }

            _signalSubscriptionsByType.Clear();
            for (var i = 0; i < _anySignalSubscriptions.Count; i++) {
                _anySignalSubscriptions[i].Deactivate();
            }

            _anySignalSubscriptions.Clear();
        }

        /// <summary>
        /// 再生を開始
        /// </summary>
        /// <returns>再生完了を待機する handle</returns>
        public AnimationGraphPlayHandle Play() {
            EnsureSchedule();
            if (IsEndTime(_currentTime)) {
                _currentTime = 0.0f;
                ClearActiveNodes();
            }

            if (_playStatus != PlayStatus.Playing) {
                _playVersion++;
                _playContinuation = null;
                _playStatus = PlayStatus.Playing;
                _loopDelayRemaining = 0.0f;
            }

            _state = AnimationGraphPlayerState.Playing;
            return new AnimationGraphPlayHandle(this, _playVersion);
        }

        /// <summary>
        /// 再生を一時停止
        /// </summary>
        public void Pause() {
            if (_state != AnimationGraphPlayerState.Playing) {
                return;
            }

            _state = AnimationGraphPlayerState.Paused;
        }

        /// <summary>
        /// 再生を停止
        /// </summary>
        public void Stop() {
            _state = AnimationGraphPlayerState.Stopped;
            _currentTime = 0.0f;
            _loopDelayRemaining = 0.0f;
            if (_playStatus == PlayStatus.Playing) {
                CompleteCurrentPlay(PlayStatus.Interrupted);
                return;
            }

            ClearActiveNodes();
        }

        /// <summary>
        /// 現在の評価状態を 0 秒へ戻してから、0 秒から指定時刻までを順方向に評価
        /// </summary>
        /// <param name="time">評価する時刻</param>
        public void Seek(float time) {
            Seek(time, true);
        }

        /// <summary>
        /// 現在の再生 handle を中断し、active node の記録は保持
        /// </summary>
        internal void InterruptPlayWithoutCancelingActiveNodes() {
            if (_playStatus != PlayStatus.Playing) {
                return;
            }

            _playStatus = PlayStatus.Interrupted;
            var continuation = _playContinuation;
            _playContinuation = null;
            continuation?.Invoke();
        }

        /// <summary>
        /// 指定時刻までを順方向に評価
        /// </summary>
        /// <param name="time">評価する時刻</param>
        /// <param name="resetEvaluatedNodes">現在の評価状態を 0 秒へ戻す場合は true</param>
        private void Seek(float time, bool resetEvaluatedNodes) {
            EnsureSchedule();
            _loopDelayRemaining = 0.0f;
            if (resetEvaluatedNodes) {
                ResetEvaluatedNodesToStart(_currentTime);
            }

            ClearActiveNodes();
            _currentTime = Mathf.Clamp(time, 0.0f, Duration);
            EvaluateCurrentTime(_currentTime, true, 0.0f, false);

            if (_state == AnimationGraphPlayerState.Playing && IsEndTime(_currentTime)) {
                _state = AnimationGraphPlayerState.Stopped;
                CompleteCurrentPlay(PlayStatus.Completed);
            }
        }

        /// <summary>
        /// 再生時間を進めて評価
        /// </summary>
        /// <param name="deltaTime">進める時間</param>
        public void Tick(float deltaTime) {
            if (_state != AnimationGraphPlayerState.Playing) {
                return;
            }

            EnsureSchedule();
            var scaledDeltaTime = Mathf.Max(0.0f, deltaTime * TimeScale);
            while (true) {
                if (_loopDelayRemaining > TimeComparisonEpsilon) {
                    if (!Loop) {
                        CompleteAfterLoopDisabled();
                        return;
                    }

                    var delayTime = Mathf.Min(scaledDeltaTime, _loopDelayRemaining);
                    _loopDelayRemaining -= delayTime;
                    scaledDeltaTime -= delayTime;
                    if (_loopDelayRemaining > TimeComparisonEpsilon || scaledDeltaTime <= 0.0f) {
                        return;
                    }
                }

                var previousTime = _currentTime;
                var duration = Duration;
                var remainingTime = Mathf.Max(0.0f, duration - previousTime);
                var stepTime = Mathf.Min(scaledDeltaTime, remainingTime);
                var playVersion = _playVersion;
                var schedule = _schedule;
                _currentTime = Mathf.Clamp(previousTime + stepTime, 0.0f, duration);
                var evaluationTime = _currentTime;
                EvaluateCurrentTime(evaluationTime, true, previousTime, true);
                if (_state != AnimationGraphPlayerState.Playing || _playVersion != playVersion
                    || _schedule != schedule || _currentTime != evaluationTime) {
                    return;
                }

                if (!IsEndTime(_currentTime)) {
                    return;
                }

                if (!Loop) {
                    CompleteCurrentPlayback();
                    return;
                }

                scaledDeltaTime -= stepTime;
                StartNextLoop();
                if (scaledDeltaTime <= 0.0f || (duration <= TimeComparisonEpsilon && LoopDelay <= TimeComparisonEpsilon)) {
                    return;
                }
            }
        }

        /// <summary>
        /// Signal を通知せず共有サイクル上の位置を反映
        /// </summary>
        /// <param name="cycleTime">Offset と再生速度を反映したサイクル時刻</param>
        internal void SynchronizeLoopCycle(double cycleTime) {
            if (!Loop || _state != AnimationGraphPlayerState.Playing) {
                return;
            }

            EnsureSchedule();
            var period = (double)Duration + LoopDelay;
            if (period <= TimeComparisonEpsilon || double.IsNaN(cycleTime) || double.IsInfinity(cycleTime)) {
                return;
            }

            var phase = cycleTime % period;
            if (phase < 0.0) {
                phase += period;
            }

            ResetEvaluatedNodesToStart(_currentTime);
            ClearActiveNodes();
            _loopDelayRemaining = 0.0f;
            _currentTime = (float)Math.Min(phase, Duration);
            EvaluateCurrentTime(_currentTime, true, 0.0f, false);
            if (phase >= Duration) {
                _currentTime = 0.0f;
                _loopDelayRemaining = (float)(period - phase);
                ClearActiveNodes();
            }
        }

        /// <summary>
        /// 指定 version の再生 handle が完了済みか判定
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>完了済みの場合は true</returns>
        internal bool IsPlayDone(int version) {
            return version != _playVersion || _playStatus != PlayStatus.Playing;
        }

        /// <summary>
        /// 指定 version の再生 handle が自然完了したか判定
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>自然完了した場合は true</returns>
        internal bool IsPlayCompleted(int version) {
            return version == _playVersion && _playStatus == PlayStatus.Completed;
        }

        /// <summary>
        /// 指定 version の再生 handle が中断されたか判定
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>中断された場合は true</returns>
        internal bool IsPlayInterrupted(int version) {
            return version != _playVersion || _playStatus == PlayStatus.Interrupted;
        }

        /// <summary>
        /// 指定 version の再生を最終フレームまで評価して完了
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>完了できた場合は true</returns>
        internal bool CompletePlay(int version) {
            if (version != _playVersion || _playStatus != PlayStatus.Playing) {
                return false;
            }

            EnsureSchedule();
            _loopDelayRemaining = 0.0f;
            var previousTime = _currentTime;
            _currentTime = Duration;
            EvaluateCurrentTime(_currentTime, true, previousTime, true);
            CompleteCurrentPlayback();
            return true;
        }

        /// <summary>
        /// 指定 version の再生を一時停止
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>一時停止できた場合は true</returns>
        internal bool PausePlay(int version) {
            if (version != _playVersion || _playStatus != PlayStatus.Playing || _state != AnimationGraphPlayerState.Playing) {
                return false;
            }

            _state = AnimationGraphPlayerState.Paused;
            return true;
        }

        /// <summary>
        /// 指定 version の一時停止中の再生を再開
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>再開できた場合は true</returns>
        internal bool ResumePlay(int version) {
            if (version != _playVersion || _playStatus != PlayStatus.Playing || _state != AnimationGraphPlayerState.Paused) {
                return false;
            }

            _state = AnimationGraphPlayerState.Playing;
            PlaybackResumed?.Invoke();
            return true;
        }

        /// <summary>
        /// 指定 version の再生を停止
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <returns>停止できた場合は true</returns>
        internal bool StopPlay(int version) {
            if (version != _playVersion || _playStatus != PlayStatus.Playing) {
                return false;
            }

            Stop();
            return true;
        }

        /// <summary>
        /// 再生する AnimationGraphAsset を設定し、再生中断 continuation を呼び出し元へ返す
        /// </summary>
        /// <param name="graphAsset">再生する AnimationGraphAsset。null の場合は設定を解除</param>
        /// <returns>再生中断後に呼び出す continuation</returns>
        internal Action SetGraphDeferredContinuation(AnimationGraphAsset graphAsset) {
            if (graphAsset != null) {
                _scheduler.SetGraph(graphAsset);
            }

            var continuation = CompleteCurrentPlayWithoutInvokingContinuation(PlayStatus.Interrupted);
            _graphAsset = graphAsset;
            _schedule = null;
            _currentTime = 0.0f;
            _loopDelayRemaining = 0.0f;
            _state = AnimationGraphPlayerState.Stopped;
            ClearActiveNodes();
            return continuation;
        }

        /// <summary>
        /// 再生完了後に次の Loop を開始
        /// </summary>
        private void StartNextLoop() {
            _currentTime = 0.0f;
            _loopDelayRemaining = LoopDelay;
            ClearActiveNodes();
        }

        /// <summary>
        /// Loop を継続せず現在の再生を完了
        /// </summary>
        private void CompleteCurrentPlayback() {
            _state = AnimationGraphPlayerState.Stopped;
            CompleteCurrentPlay(PlayStatus.Completed);
        }

        /// <summary>
        /// LoopDelay 中に Loop が無効化された場合の再生完了処理
        /// </summary>
        private void CompleteAfterLoopDisabled() {
            _loopDelayRemaining = 0.0f;
            _currentTime = Duration;
            CompleteCurrentPlayback();
        }

        /// <summary>
        /// 指定 version の再生完了 continuation を登録
        /// </summary>
        /// <param name="version">再生 version</param>
        /// <param name="continuation">再開処理</param>
        internal void RegisterPlayContinuation(int version, Action continuation) {
            if (IsPlayDone(version)) {
                continuation();
                return;
            }

            _playContinuation += continuation;
        }

        /// <summary>
        /// 再生に必要な参照が設定済みであることを検証
        /// </summary>
        private void EnsureReady() {
            if (_graphAsset == null) {
                throw new InvalidOperationException("AnimationGraphAsset is not set");
            }

            if (_context == null) {
                throw new InvalidOperationException("IAnimationGraphContext is not set");
            }
        }

        /// <summary>
        /// スケジュールが構築済みであることを保証
        /// </summary>
        private void EnsureSchedule() {
            if (_schedule != null) {
                return;
            }

            RebuildSchedule();
        }

        /// <summary>
        /// 現在の再生 handle を完了状態にする
        /// </summary>
        /// <param name="playStatus">設定する完了状態</param>
        private void CompleteCurrentPlay(PlayStatus playStatus) {
            var continuation = CompleteCurrentPlayWithoutInvokingContinuation(playStatus);
            continuation?.Invoke();
        }

        /// <summary>
        /// 現在の再生 handle を完了状態にし、continuation を呼び出し元へ返す
        /// </summary>
        /// <param name="playStatus">設定する完了状態</param>
        /// <returns>再生完了後に呼び出す continuation</returns>
        private Action CompleteCurrentPlayWithoutInvokingContinuation(PlayStatus playStatus) {
            if (_playStatus != PlayStatus.Playing) {
                return null;
            }

            if (playStatus == PlayStatus.Interrupted) {
                CancelActiveNodes();
            }
            else {
                ClearActiveNodes(false);
            }

            _playStatus = playStatus;
            var continuation = _playContinuation;
            _playContinuation = null;
            return continuation;
        }

        /// <summary>
        /// 直前に active だったノードへキャンセルを通知
        /// </summary>
        private void CancelActiveNodes() {
            for (var i = 0; i < _activeScheduledNodes.Count; i++) {
                var scheduledNode = _activeScheduledNodes[i];
                var context = scheduledNode.Context ?? _context;
                if (scheduledNode.Node is IActionNodeStateExecutor stateExecutor) {
                    stateExecutor.Cancel(scheduledNode.Seed, context, GetActionNodeState(scheduledNode));
                    continue;
                }

                ((INodeExecutor)scheduledNode.Node).Cancel(scheduledNode.Seed, context);
            }

            ClearActiveNodes();
        }

        /// <summary>
        /// active node の記録をクリア
        /// </summary>
        /// <param name="clearActionNodeStates">Discard captured state when starting a new playback</param>
        private void ClearActiveNodes(bool clearActionNodeStates = true) {
            _activeScheduledNodes.Clear();
            _nextActiveScheduledNodes.Clear();
            if (clearActionNodeStates) {
                _actionNodeStates = Array.Empty<IActionNodeState>();
            }
        }

        /// <summary>
        /// Restores evaluated Tween values in reverse order and evaluates other nodes at their initial local time
        /// </summary>
        /// <param name="fromTime">巻き戻しを開始する時刻</param>
        private void ResetEvaluatedNodesToStart(float fromTime) {
            if (_schedule == null) {
                return;
            }

            var nodes = _schedule.Nodes;
            for (var i = nodes.Count - 1; i >= 0; i--) {
                var scheduledNode = nodes[i];
                if (scheduledNode.StartTime > fromTime + TimeComparisonEpsilon) {
                    continue;
                }

                if (scheduledNode.Node is IActionNodeStateRestorer restorer) {
                    restorer.RestoreBaseValue(scheduledNode.Context ?? _context, GetActionNodeState(scheduledNode));
                }
                else if (fromTime > TimeComparisonEpsilon) {
                    EvaluateScheduledNode(scheduledNode, 0.0f);
                }
            }
        }

        /// <summary>
        /// 現在時刻の active node を評価
        /// </summary>
        /// <param name="currentTime">評価時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <param name="dispatchSignals">Signal を通知する場合は true</param>
        private void EvaluateCurrentTime(float currentTime, bool includeCrossedNodes, float previousTime, bool dispatchSignals) {
            _nextActiveScheduledNodes.Clear();
            var nodes = _schedule.Nodes;
            for (var i = 0; i < nodes.Count; i++) {
                EvaluateScheduledNodeAtCurrentTime(nodes[i], currentTime, includeCrossedNodes, previousTime, dispatchSignals);
            }

            (_activeScheduledNodes, _nextActiveScheduledNodes) = (_nextActiveScheduledNodes, _activeScheduledNodes);
        }

        /// <summary>
        /// scheduled node を現在時刻または通過した端時刻で評価
        /// </summary>
        /// <param name="scheduledNode">評価対象の scheduled node</param>
        /// <param name="currentTime">評価時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <param name="dispatchSignals">Signal を通知する場合は true</param>
        private void EvaluateScheduledNodeAtCurrentTime(ScheduledNode scheduledNode, float currentTime, bool includeCrossedNodes, float previousTime, bool dispatchSignals) {
            var wasActive = IsRecordedActive(scheduledNode);
            var isActive = IsActive(scheduledNode, currentTime, includeCrossedNodes, previousTime);
            var isCrossedEndTime = IsCrossedEndTime(scheduledNode, currentTime, includeCrossedNodes, previousTime);
            if (!isActive && !isCrossedEndTime) {
                return;
            }

            if (!wasActive && IsCrossedStartTime(scheduledNode, currentTime, includeCrossedNodes, previousTime)) {
                EnterScheduledNode(scheduledNode, dispatchSignals);
            }

            var localTime = isActive ? CalculateLocalTime(scheduledNode, currentTime) : scheduledNode.Duration;
            EvaluateScheduledNode(scheduledNode, localTime);

            if (ShouldExitScheduledNode(scheduledNode, currentTime, includeCrossedNodes, previousTime)) {
                ExitScheduledNode(scheduledNode, dispatchSignals);
                return;
            }

            if (ShouldRemainActive(scheduledNode, currentTime)) {
                _nextActiveScheduledNodes.Add(scheduledNode);
            }
        }

        /// <summary>
        /// scheduled node が前回評価後も active として記録されていたか判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <returns>active として記録されていた場合は true</returns>
        private bool IsRecordedActive(ScheduledNode scheduledNode) {
            for (var i = 0; i < _activeScheduledNodes.Count; i++) {
                if (_activeScheduledNodes[i].StableOrder == scheduledNode.StableOrder) {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 指定ノードが現在時刻で active か判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <param name="currentTime">判定時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <returns>active の場合は true</returns>
        private bool IsActive(ScheduledNode scheduledNode, float currentTime, bool includeCrossedNodes, float previousTime) {
            if (scheduledNode.Duration <= TimeComparisonEpsilon) {
                if (Mathf.Abs(currentTime - scheduledNode.StartTime) <= TimeComparisonEpsilon) {
                    return true;
                }

                return includeCrossedNodes && ContainsTimeBetween(previousTime, currentTime, scheduledNode.StartTime);
            }

            return scheduledNode.StartTime - TimeComparisonEpsilon <= currentTime
                && currentTime <= scheduledNode.EndTime + TimeComparisonEpsilon;
        }

        /// <summary>
        /// 前回時刻と今回時刻の間で non-zero duration node の終了時刻を通過したか判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <param name="currentTime">判定時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <returns>終了時刻を通過した場合は true</returns>
        private bool IsCrossedEndTime(ScheduledNode scheduledNode, float currentTime, bool includeCrossedNodes, float previousTime) {
            return includeCrossedNodes
                && scheduledNode.Duration > TimeComparisonEpsilon
                && previousTime < scheduledNode.EndTime - TimeComparisonEpsilon
                && scheduledNode.EndTime + TimeComparisonEpsilon < currentTime;
        }

        /// <summary>
        /// 前回時刻と今回時刻の間で node の開始時刻に到達したか判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <param name="currentTime">判定時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <returns>開始時刻に到達した場合は true</returns>
        private bool IsCrossedStartTime(ScheduledNode scheduledNode, float currentTime, bool includeCrossedNodes, float previousTime) {
            if (Mathf.Abs(currentTime - scheduledNode.StartTime) <= TimeComparisonEpsilon) {
                return true;
            }

            return includeCrossedNodes && ContainsTimeBetween(previousTime, currentTime, scheduledNode.StartTime);
        }

        /// <summary>
        /// scheduled node を今回評価後も active として保持するか判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <param name="currentTime">評価時刻</param>
        /// <returns>active として保持する場合は true</returns>
        private bool ShouldRemainActive(ScheduledNode scheduledNode, float currentTime) {
            return scheduledNode.Duration > TimeComparisonEpsilon
                && scheduledNode.StartTime - TimeComparisonEpsilon <= currentTime
                && currentTime < scheduledNode.EndTime - TimeComparisonEpsilon;
        }

        /// <summary>
        /// scheduled node を今回評価後に終了させるか判定
        /// </summary>
        /// <param name="scheduledNode">判定対象の scheduled node</param>
        /// <param name="currentTime">評価時刻</param>
        /// <param name="includeCrossedNodes">通過した node の端時刻も評価する場合は true</param>
        /// <param name="previousTime">直前時刻</param>
        /// <returns>終了させる場合は true</returns>
        private bool ShouldExitScheduledNode(ScheduledNode scheduledNode, float currentTime, bool includeCrossedNodes, float previousTime) {
            if (scheduledNode.Duration <= TimeComparisonEpsilon) {
                return true;
            }

            return currentTime >= scheduledNode.EndTime - TimeComparisonEpsilon
                || includeCrossedNodes
                && previousTime < scheduledNode.EndTime - TimeComparisonEpsilon
                && scheduledNode.EndTime <= currentTime + TimeComparisonEpsilon;
        }

        /// <summary>
        /// 指定時刻が 2 つの時刻の間に含まれるか判定
        /// </summary>
        /// <param name="from">片方の時刻</param>
        /// <param name="to">もう片方の時刻</param>
        /// <param name="time">判定対象時刻</param>
        /// <returns>含まれる場合は true</returns>
        private bool ContainsTimeBetween(float from, float to, float time) {
            return Mathf.Min(from, to) - TimeComparisonEpsilon <= time
                && time <= Mathf.Max(from, to) + TimeComparisonEpsilon;
        }

        /// <summary>
        /// scheduled node の local time を計算
        /// </summary>
        /// <param name="scheduledNode">対象の scheduled node</param>
        /// <param name="currentTime">評価時刻</param>
        /// <returns>local time</returns>
        private float CalculateLocalTime(ScheduledNode scheduledNode, float currentTime) {
            if (scheduledNode.Duration <= TimeComparisonEpsilon) {
                return 0.0f;
            }

            return Mathf.Clamp(currentTime - scheduledNode.StartTime, 0.0f, scheduledNode.Duration);
        }

        /// <summary>
        /// scheduled node を指定 local time で評価
        /// </summary>
        /// <param name="scheduledNode">評価対象の scheduled node</param>
        /// <param name="localTime">評価に使用する local time</param>
        private void EvaluateScheduledNode(ScheduledNode scheduledNode, float localTime) {
            var executor = (INodeExecutor)scheduledNode.Node;
            var context = scheduledNode.Context ?? _context;
            if (scheduledNode.Node is IActionNodeStateExecutor stateExecutor) {
                stateExecutor.Evaluate(scheduledNode.Seed, localTime, scheduledNode.Duration, context, GetActionNodeState(scheduledNode));
                return;
            }

            executor.Evaluate(scheduledNode.Seed, localTime, scheduledNode.Duration, context);
        }

        /// <summary>
        /// scheduled node の開始処理を実行
        /// </summary>
        /// <param name="scheduledNode">開始する scheduled node</param>
        /// <param name="dispatchSignals">Signal を通知する場合は true</param>
        private void EnterScheduledNode(ScheduledNode scheduledNode, bool dispatchSignals) {
            var context = scheduledNode.Context ?? _context;
            if (dispatchSignals) {
                DispatchSignals(scheduledNode.Node.EnterSignals, scheduledNode.Seed);
            }

            if (scheduledNode.Node is IActionNodeStateExecutor stateExecutor) {
                stateExecutor.Enter(scheduledNode.Seed, context, GetActionNodeState(scheduledNode));
                return;
            }

            ((INodeExecutor)scheduledNode.Node).Enter(scheduledNode.Seed, context);
        }

        /// <summary>
        /// scheduled node の終了処理を実行
        /// </summary>
        /// <param name="scheduledNode">終了する scheduled node</param>
        /// <param name="dispatchSignals">Signal を通知する場合は true</param>
        private void ExitScheduledNode(ScheduledNode scheduledNode, bool dispatchSignals) {
            var context = scheduledNode.Context ?? _context;
            if (scheduledNode.Node is IActionNodeStateExecutor stateExecutor) {
                stateExecutor.Exit(scheduledNode.Seed, context, GetActionNodeState(scheduledNode));
            }
            else {
                ((INodeExecutor)scheduledNode.Node).Exit(scheduledNode.Seed, context);
            }

            if (dispatchSignals) {
                DispatchSignals(scheduledNode.Node.ExitSignals, scheduledNode.Seed);
            }
        }

        /// <summary>
        /// scheduled ActionNode に対応する実行状態を取得
        /// </summary>
        /// <param name="scheduledNode">状態を取得する scheduled node</param>
        /// <returns>実行状態。状態を使用しない場合は null</returns>
        private IActionNodeState GetActionNodeState(ScheduledNode scheduledNode) {
            EnsureActionNodeStates();
            if (scheduledNode.StableOrder < 0 || scheduledNode.StableOrder >= _actionNodeStates.Length) {
                throw new InvalidOperationException($"ScheduledNode stable order '{scheduledNode.StableOrder}' is out of range");
            }

            return _actionNodeStates[scheduledNode.StableOrder];
        }

        /// <summary>
        /// 現在の schedule に対応する ActionNode 実行状態を生成
        /// </summary>
        private void EnsureActionNodeStates() {
            var nodes = _schedule.Nodes;
            if (_actionNodeStates.Length == nodes.Count) {
                return;
            }

            var states = new IActionNodeState[nodes.Count];
            for (var i = 0; i < nodes.Count; i++) {
                var scheduledNode = nodes[i];
                if (scheduledNode.Node is not IActionNodeStateExecutor stateExecutor) {
                    continue;
                }

                if (scheduledNode.StableOrder < 0 || scheduledNode.StableOrder >= states.Length) {
                    throw new InvalidOperationException($"ScheduledNode stable order '{scheduledNode.StableOrder}' is out of range");
                }

                states[scheduledNode.StableOrder] = stateExecutor.CreateState();
            }

            _actionNodeStates = states;
        }

        /// <summary>
        /// シグナル一覧を通知
        /// </summary>
        /// <param name="signals">通知するシグナル一覧</param>
        /// <param name="seed">評価に使用するシード</param>
        private void DispatchSignals(IReadOnlyList<Signal> signals, int seed) {
            for (var i = 0; i < signals.Count; i++) {
                var signal = signals[i];
                if (signal == null) {
                    continue;
                }

                ((ISignalExecutor)signal).Dispatch(seed, _context);
                NotifySignalSubscribers(signal);
                NotifyAnySignalSubscribers(signal);
            }
        }

        /// <summary>
        /// Signal 購読者へ通知
        /// </summary>
        /// <param name="signal">通知する Signal</param>
        private void NotifySignalSubscribers(Signal signal) {
            if (!_signalSubscriptionsByType.TryGetValue(signal.GetType(), out var callbacks)) {
                return;
            }

            var callbackSnapshot = callbacks.ToArray();
            for (var i = 0; i < callbackSnapshot.Length; i++) {
                callbackSnapshot[i].Invoke(signal, _context);
            }
        }

        /// <summary>
        /// すべての Signal 型の購読者へ通知
        /// </summary>
        /// <param name="signal">通知する Signal</param>
        private void NotifyAnySignalSubscribers(Signal signal) {
            var callbackSnapshot = _anySignalSubscriptions.ToArray();
            for (var i = 0; i < callbackSnapshot.Length; i++) {
                callbackSnapshot[i].Invoke(signal, _context);
            }
        }

        /// <summary>
        /// Signal 購読を解除
        /// </summary>
        /// <param name="signalType">購読対象 Signal 型</param>
        /// <param name="subscription">解除する subscription</param>
        private void RemoveSignalSubscription(Type signalType, SignalSubscription subscription) {
            if (signalType == null) {
                _anySignalSubscriptions.Remove(subscription);
                return;
            }

            if (!_signalSubscriptionsByType.TryGetValue(signalType, out var callbacks)) {
                return;
            }

            callbacks.Remove(subscription);
            if (callbacks.Count == 0) {
                _signalSubscriptionsByType.Remove(signalType);
            }
        }

        /// <summary>
        /// 指定時刻が終了時刻か判定
        /// </summary>
        /// <param name="time">判定対象時刻</param>
        /// <returns>終了時刻の場合は true</returns>
        private bool IsEndTime(float time) {
            return Mathf.Abs(time - Duration) <= TimeComparisonEpsilon;
        }
    }
}
