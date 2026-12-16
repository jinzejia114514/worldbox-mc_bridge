using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 每个正式档案路径一个串行写入线程。主线程只提交冻结的 JSON 字符串；
    /// 旧会话的晚到保存与新会话不会乱序，写入队列未清空前拒绝同名重连。
    /// </summary>
    internal static class RpgSaveWorkers
    {
        private sealed class Job
        {
            public string Path;
            public string Snapshot;
            public Action<bool, string> Completed;
        }

        private sealed class Lane
        {
            private readonly object _gate = new object();
            private readonly Queue<Job> _queue = new Queue<Job>();
            private Thread _thread;
            private int _pending;
            private string _lastError;

            public void Enqueue(Job job)
            {
                lock (_gate)
                {
                    _queue.Enqueue(job);
                    _pending++;
                    if (_thread == null)
                    {
                        _thread = new Thread(Loop) { IsBackground = true, Name = "RpgSave-" + LaneName(job.Path) };
                        _thread.Start();
                    }
                    Monitor.Pulse(_gate);
                }
            }

            public bool IsBusy
            {
                get { lock (_gate) return _pending > 0; }
            }

            public string LastError
            {
                get { lock (_gate) return _lastError; }
            }

            public bool WaitIdle(int timeoutMs)
            {
                lock (_gate)
                {
                    if (_pending == 0) return true;
                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMs));
                    while (_pending > 0)
                    {
                        int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                        if (remaining <= 0 || !Monitor.Wait(_gate, remaining))
                            return _pending == 0;
                    }
                    return true;
                }
            }

            private void Loop()
            {
                while (true)
                {
                    Job job;
                    lock (_gate)
                    {
                        while (_queue.Count == 0) Monitor.Wait(_gate);
                        job = _queue.Dequeue();
                    }

                    string error = null;
                    try
                    {
                        RpgProfileStore.Save(job.Path, job.Snapshot);
                    }
                    catch (Exception e)
                    {
                        error = e.Message;
                        Main.Log("[rpg] save failed for " + LaneName(job.Path) + ": " + e.Message);
                    }

                    lock (_gate)
                    {
                        _lastError = error;
                        _pending--;
                        Monitor.PulseAll(_gate);
                    }
                    if (job.Completed != null)
                    {
                        try { job.Completed(error == null, error); }
                        catch (Exception e) { Main.Log("[rpg] save completion callback failed: " + e.Message); }
                    }
                }
            }
        }

        private static readonly object Lock = new object();
        private static readonly Dictionary<string, Lane> Lanes =
            new Dictionary<string, Lane>(Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        internal static void Enqueue(string path, string snapshot, Action<bool, string> completed)
        {
            if (string.IsNullOrEmpty(path))
            {
                if (completed != null) completed(true, null);
                return;
            }
            string canonical = Path.GetFullPath(path);
            Lane lane;
            lock (Lock)
            {
                if (!Lanes.TryGetValue(canonical, out lane))
                {
                    lane = new Lane();
                    Lanes[canonical] = lane;
                }
            }
            lane.Enqueue(new Job { Path = canonical, Snapshot = snapshot, Completed = completed });
        }

        internal static bool IsBusy(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string canonical = Path.GetFullPath(path);
            lock (Lock)
            {
                Lane lane;
                return Lanes.TryGetValue(canonical, out lane) && lane.IsBusy;
            }
        }

        internal static string LastError(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string canonical = Path.GetFullPath(path);
            lock (Lock)
            {
                Lane lane;
                return Lanes.TryGetValue(canonical, out lane) ? lane.LastError : null;
            }
        }

        /// <summary>离线测试与受控关闭时等待写入完成；玩家主线程不调用。</summary>
        internal static bool WaitIdle(string path, int timeoutMs)
        {
            if (string.IsNullOrEmpty(path)) return true;
            string canonical = Path.GetFullPath(path);
            Lane lane;
            lock (Lock) Lanes.TryGetValue(canonical, out lane);
            return lane == null || lane.WaitIdle(timeoutMs);
        }

        private static string LaneName(string path)
        {
            try { return Path.GetFileName(path); }
            catch { return "profile"; }
        }
    }
}
