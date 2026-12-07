using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace PackSync;

internal sealed class MemoryAudio : IDisposable
{
    private sealed record AudioData(byte[] Bytes, string Mime);
    private readonly ConcurrentDictionary<string, AudioData> responses = new();
    private TcpListener? listener;
    private int activeRequests;

    internal IEnumerator Decode(string path, byte[] bytes, Action<AudioClip?> loaded, Func<bool>? stillNeeded = null)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var (type, mime) = extension switch
        {
            ".wav" => (AudioType.WAV, "audio/wav"),
            ".ogg" => (AudioType.OGGVORBIS, "audio/ogg"),
            ".mp3" => (AudioType.MPEG, "audio/mpeg"),
            _ => (AudioType.UNKNOWN, "")
        };
        if (type == AudioType.UNKNOWN)
        {
            loaded(null);
            yield break;
        }
        while (activeRequests >= 4)
        {
            if (stillNeeded?.Invoke() == false) yield break;
            yield return null;
        }
        if (stillNeeded?.Invoke() == false) yield break;
        try { EnsureListening(); }
        catch (SocketException)
        {
            loaded(null);
            yield break;
        }
        var token = Guid.NewGuid().ToString("N") + extension;
        responses[token] = new AudioData(bytes, mime);
        var port = ((IPEndPoint)listener!.LocalEndpoint).Port;
        activeRequests++;
        try
        {
            using var request = UnityWebRequestMultimedia.GetAudioClip($"http://127.0.0.1:{port}/{token}", type);
            request.timeout = 10;
            yield return request.SendWebRequest();
            var clip = request.result == UnityWebRequest.Result.Success ? DownloadHandlerAudioClip.GetContent(request) : null;
            if (clip != null && (clip.length > 30 || clip.channels > 2 || clip.frequency > 48000))
            {
                UnityEngine.Object.Destroy(clip);
                clip = null;
            }
            if (clip != null) clip.name = Path.GetFileNameWithoutExtension(path);
            loaded(clip);
        }
        finally
        {
            activeRequests--;
            responses.TryRemove(token, out _);
        }
    }

    private void EnsureListening()
    {
        if (listener != null) return;
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start(16);
        listener = server;
        _ = Task.Run(() => Serve(server));
    }

    private async Task Serve(TcpListener server)
    {
        using var slots = new SemaphoreSlim(8);
        var jobs = new List<Task>();
        try
        {
            while (true)
            {
                var socket = await server.AcceptTcpClientAsync();
                jobs.RemoveAll(task => task.IsCompleted);
                if (!slots.Wait(0))
                {
                    socket.Dispose();
                    continue;
                }
                jobs.Add(Task.Run(() =>
                {
                    try { Respond(socket); }
                    catch (IOException) { }
                    catch (SocketException) { }
                    finally { slots.Release(); }
                }));
            }
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally { await Task.WhenAll(jobs); }
    }

    private void Respond(TcpClient socket)
    {
        using (socket)
        {
            socket.ReceiveTimeout = 1500;
            socket.SendTimeout = 3000;
            using var stream = socket.GetStream();
            var header = new byte[4096];
            var count = 0;
            while (count < header.Length)
            {
                var b = stream.ReadByte();
                if (b < 0) return;
                header[count++] = (byte)b;
                if (count >= 4 && header[count - 4] == 13 && header[count - 3] == 10 &&
                    header[count - 2] == 13 && header[count - 1] == 10) break;
            }
            if (count == header.Length) return;
            var end = Array.IndexOf(header, (byte)13, 0, count);
            if (end < 0) return;
            var line = Encoding.ASCII.GetString(header, 0, end).Split(' ');
            if (line.Length != 3 || line[0] != "GET" || line[1].Length > 50 || !line[1].StartsWith("/") ||
                !responses.TryGetValue(line[1].Substring(1), out var item)) return;
            var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {item.Mime}\r\nContent-Length: {item.Bytes.Length}\r\nConnection: close\r\n\r\n");
            stream.Write(response, 0, response.Length);
            stream.Write(item.Bytes, 0, item.Bytes.Length);
        }
    }

    public void Dispose()
    {
        listener?.Stop();
        listener = null;
        responses.Clear();
    }
}