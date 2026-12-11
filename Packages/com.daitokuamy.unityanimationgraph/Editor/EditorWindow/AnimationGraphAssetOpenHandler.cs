using UnityEditor;
using UnityEditor.Callbacks;
#if UNITY_6000_3_OR_NEWER
using UnityEngine;
#endif

namespace UnityAnimationGraph.Editor {
    /// <summary>
    /// AnimationGraphAsset の open 操作を Animation Graph EditorWindow に接続するクラス
    /// </summary>
    internal static class AnimationGraphAssetOpenHandler {
        /// <summary>
        /// Project Window で Asset が開かれたときの処理
        /// </summary>
        /// <param name="assetId">開かれた Asset の ID</param>
        /// <param name="line">開かれた行番号</param>
        /// <returns>AnimationGraphAsset を処理した場合は true</returns>
        [OnOpenAsset]
#if UNITY_6000_3_OR_NEWER
        private static bool OnOpenAsset(EntityId assetId, int line) {
            var asset = EditorUtility.EntityIdToObject(assetId);
#else
        private static bool OnOpenAsset(int assetId, int line) {
            var asset = EditorUtility.InstanceIDToObject(assetId);
#endif
            if (asset is not AnimationGraphAsset graphAsset) {
                return false;
            }

            AnimationGraphEditorWindow.Open(graphAsset);
            return true;
        }
    }
}
