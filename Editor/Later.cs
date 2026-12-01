using System;
using UnityEditor;

namespace FlexLab.Live
{
    /// Run once on the next editor update. EditorApplication.delayCall waits for windows to repaint, and Unity in the
    /// background (the agent works while the person is in another app) doesn't repaint — the call would wait for focus.
    static class Later
    {
        public static void Run(Action action)
        {
            EditorApplication.CallbackFunction once = null;
            once = () => { EditorApplication.update -= once; action(); };
            EditorApplication.update += once;
        }
    }
}
