using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

// 监听器实例标识一次运行。Stop 与连接登记互斥，旧线程不能把连接交给新一轮服务。
internal sealed class McListener
{
    private readonly object _gate = new object();
    private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
    private volatile TcpListener _listener;

    internal void Start(int port, Action<TcpClient> handle, Action<Exception> report)
    {
        lock (_gate)
        {
            if (_listener != null) return;
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
                _listener = listener;
                new Thread(() => Accept(listener, handle, report))
                    { IsBackground = true, Name = "McAccept" }.Start();
            }
            catch
            {
                _listener = null;
                listener.Stop();
                throw;
            }
        }
    }

    internal void Stop()
    {
        TcpClient[] clients;
        lock (_gate)
        {
            var listener = _listener;
            if (listener == null) return;
            _listener = null;
            listener.Stop();
            clients = new TcpClient[_clients.Count];
            _clients.CopyTo(clients);
            _clients.Clear();
        }
        // 不持锁关闭套接字，唤醒阻塞在握手或收包的连接。
        foreach (var client in clients) client.Close();
    }

    private void Accept(TcpListener listener, Action<TcpClient> handle, Action<Exception> report)
    {
        while (_listener == listener)
        {
            TcpClient client = null;
            try
            {
                client = listener.AcceptTcpClient();
                lock (_gate)
                {
                    if (_listener != listener)
                    {
                        client.Close();
                        return;
                    }
                    _clients.Add(client);
                    new Thread(() =>
                    {
                        try { if (_listener == listener) handle(client); }
                        catch (Exception e) { if (_listener == listener) report(e); }
                        finally { Release(client); }
                    }) { IsBackground = true, Name = "McConn" }.Start();
                }
            }
            catch (Exception e)
            {
                if (client != null) Release(client);
                if (_listener != listener) return;
                report(e);
                Thread.Sleep(200);
            }
        }
    }

    private void Release(TcpClient client)
    {
        lock (_gate)
        {
            if (!_clients.Remove(client)) return;
        }
        client.Close();
    }
}
