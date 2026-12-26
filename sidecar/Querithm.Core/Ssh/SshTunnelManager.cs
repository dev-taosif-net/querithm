using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Core.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Querithm.Core.Ssh;

/// <summary>
/// SSH tunnels to database servers behind a bastion. One SSH connection per (profile, bastion, target),
/// forwarding a local port on 127.0.0.1 — the drivers can only dial TCP. That listener is the single exception to
/// "the sidecar binds no TCP port" (§16): it is loopback-only, ephemeral, and every accepted connection is checked
/// before a channel opens — its client socket must belong to this process (Linux, Windows), else (where the OS cannot
/// tell) it must arrive inside a connect window that one of our own driver opens holds. Everything else is dropped.
/// </summary>
public sealed class SshTunnelManager(KnownHosts known, ILogger log) : IAsyncDisposable
{
    public sealed class Tunnel : IDisposable
    {
        internal SshClient Client { get; init; } = null!;
        internal ForwardedPortLocal Forward { get; init; } = null!;
        /// <summary>M8: what the sign-in made that the client does not dispose (the key file); disposed with the tunnel.</summary>
        internal IReadOnlyList<IDisposable> Owned { get; init; } = [];
        public required string Key { get; init; }
        public required string ProfileId { get; init; }
        readonly List<Ticket> _tickets = [];
        public long Refused;
        public volatile bool Dead;

        readonly List<WeakReference<DbConnection>> _users = [];
        int _opening;
        bool _retired;

        /// <summary>A connection is about to be opened through it, so it is not closed as unused. False = it just was: ask for another.</summary>
        internal bool TryUse()
        {
            lock (_users)
            {
                if (_retired) return false;
                _opening++;
                return true;
            }
        }

        /// <summary>The end of what <see cref="TryUse"/> began: the connection that runs through it, or null when the open failed.</summary>
        internal void Used(DbConnection? opened)
        {
            ForgetClosed();
            lock (_users)
            {
                _opening--;
                if (opened != null) _users.Add(new(opened));
            }
        }

        /// <summary>Takes it out of use when no connection runs or opens through it; its owner then disposes it.</summary>
        internal bool TryRetire()
        {
            ForgetClosed();
            lock (_users)
            {
                if (_opening > 0 || _users.Count > 0) return false;
                return _retired = Dead = true;
            }
        }

        /// <summary>The drivers are asked outside the lock; a connection that closed never opens again.</summary>
        void ForgetClosed()
        {
            WeakReference<DbConnection>[] all;
            lock (_users) all = [.. _users];
            var gone = all.Where(static u => !u.TryGetTarget(out var c) || Closed(c)).ToHashSet();
            if (gone.Count > 0) lock (_users) _users.RemoveAll(gone.Contains);
        }

        static bool Closed(DbConnection c)
        {
            try { return c.State is System.Data.ConnectionState.Closed or System.Data.ConnectionState.Broken; }
            catch (InvalidOperationException) { return false; } // between two states (Npgsql): the next look tells
        }

        /// <summary>
        /// Whether the SSH server gets to the target: the forward accepts every connection and closes it at once when it does not,
        /// without a word (SSH.NET). True also when nothing was found out within <paramref name="limit"/>.
        /// </summary>
        internal async Task<bool> ReachesTargetAsync(TimeSpan limit, CancellationToken ct)
        {
            using var window = Expect();
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(limit);
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await probe.ConnectAsync(Local, bound.Token).ConfigureAwait(false);
                return await probe.ReceiveAsync(new byte[1], SocketFlags.None, bound.Token).ConfigureAwait(false) > 0 || !Alive;
            }
            catch (OperationCanceledException) { return true; } // still open: somebody is there, and waits for the client to speak
            catch (SocketException) { return !Alive; }
        }

        public IPEndPoint Local => new(IPAddress.Loopback, (int)Forward.BoundPort);
        public bool Alive => !Dead && (Up?.Invoke() ?? (Client.IsConnected && Forward.IsStarted));

        /// <summary>Tests: a tunnel without a bastion has no SSH connection to ask.</summary>
        internal Func<bool>? Up { get; init; }

        internal sealed class Ticket { public bool Used; }

        /// <summary>A connect window for one driver open: <paramref name="connections"/> connections (1–4) may come in while it is held.</summary>
        public IDisposable Expect(int connections = 1)
        {
            var mine = Enumerable.Range(0, Math.Clamp(connections, 1, 4)).Select(_ => new Ticket()).ToList();
            lock (_tickets) _tickets.AddRange(mine);
            return new Releaser(() => { lock (_tickets) _tickets.RemoveAll(mine.Contains); });
        }

        internal bool TakeTicket()
        {
            lock (_tickets)
            {
                var t = _tickets.FirstOrDefault(x => !x.Used);
                if (t == null) return false;
                t.Used = true;
                return true;
            }
        }

        public void Dispose()
        {
            Dead = true;
            try { Forward.Stop(); } catch { /* already stopped */ }
            try { Client.Dispose(); } catch { /* already gone */ }
            DisposeAll(Owned);
        }
    }

    static void DisposeAll(IEnumerable<IDisposable> items)
    {
        foreach (var d in items)
            try { d.Dispose(); } catch { /* already gone */ }
    }

    /// <summary>Test seam: sees the SSH client and each key file an open makes, as it makes them.</summary>
    internal static readonly AsyncLocal<Action<IDisposable>?> Created = new();

    sealed class Releaser(Action release) : IDisposable
    {
        int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) release(); }
    }

    readonly ConcurrentDictionary<string, Tunnel> _tunnels = new();
    /// <summary>One for each tunnel, so an SSH server that does not answer holds up nobody else's. They stay: a few bytes for each address used.</summary>
    readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    /// <summary>Test seam: who owns a connection's client end. A test answers null, "the OS cannot tell", as on macOS.</summary>
    internal Func<IPEndPoint, IPEndPoint, bool?> IsOwn { get; set; } = PeerOwnership.IsOwnConnection;

    /// <summary>Test seam: makes the tunnel to a target instead of a bastion.</summary>
    internal Func<Profile, string, int, Tunnel>? OpenSeam { get; set; }

    public KnownHosts KnownHosts => known;

    /// <summary>The untrusted keys bastions presented to this sidecar; ssh.trustHostKey trusts only one of them (M2).</summary>
    public PresentedHostKeys Presented { get; } = new();

    /// <summary>
    /// Records a key the user trusted in the UI. Only a key a bastion presented to this sidecar in the last
    /// <see cref="PresentedHostKeys.Lifetime"/> (exactly: host, port, algorithm, fingerprint) is accepted; the webview
    /// cannot pre-trust a key it chose.
    /// </summary>
    public void Trust(SshHostKey key)
    {
        if (!Presented.Take(key))
            throw new QuerithmException("sshHostKeyNotPresented",
                $"The SSH server {key.Host}:{key.Port} did not present that key to Querithm (or it was shown more than {PresentedHostKeys.Lifetime.TotalMinutes:0} minutes ago). Connect again and compare the fingerprint it shows.");
        known.Trust(key);
    }

    static string KeyOf(Profile p, string targetHost, int targetPort)
    {
        var s = p.Ssh!;
        return string.Join('|', p.Id, s.Host, s.Port ?? 22, s.Username, s.Auth, s.KeyPath, targetHost, targetPort);
    }

    /// <summary>The live tunnel for the profile's target, opening (or re-opening a dropped) one when needed.</summary>
    public async Task<Tunnel> EnsureAsync(Profile p, string? sshSecret, string targetHost, int targetPort, CancellationToken ct)
    {
        var key = KeyOf(p, targetHost, targetPort);
        if (_tunnels.TryGetValue(key, out var t) && t.Alive) return t;
        var gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tunnels.TryGetValue(key, out t) && t.Alive) return t;
            if (t != null)
            {
                log.LogInformation("SSH tunnel for {Profile} was closed; reconnecting", p.Id);
                t.Dispose();
            }
            t = await OpenAsync(p, sshSecret, targetHost, targetPort, key, ct).ConfigureAwait(false);
            _tunnels[key] = t;
            return t;
        }
        finally { gate.Release(); }
    }

    /// <summary>A tunnel of its own (profile tests): not shared, closed by the caller.</summary>
    public Task<Tunnel> OpenTemporaryAsync(Profile p, string? sshSecret, string targetHost, int targetPort, CancellationToken ct) =>
        OpenAsync(p, sshSecret, targetHost, targetPort, KeyOf(p, targetHost, targetPort) + "|temp", ct);

    async Task<Tunnel> OpenAsync(Profile p, string? sshSecret, string targetHost, int targetPort, string key, CancellationToken ct)
    {
        var s = p.Ssh ?? throw QuerithmException.Invalid("The profile has no SSH settings.");
        if (OpenSeam != null) return OpenSeam(p, targetHost, targetPort);
        var port = s.Port is > 0 ? s.Port.Value : 22;
        LogScrubber.RegisterSecret(sshSecret);
        var owned = new List<IDisposable>();
        SshClient client;
        try
        {
            var info = Harden(new ConnectionInfo(s.Host, port, s.Username, Authentication(s, sshSecret, owned)) { Timeout = TimeSpan.FromSeconds(Math.Max(1, p.TimeoutS ?? 15)) });
            client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        }
        catch
        {
            DisposeAll(owned);
            throw;
        }
        Created.Value?.Invoke(client);
        try
        {
            return await ConnectAndForwardAsync(p, s, port, client, owned, targetHost, targetPort, key, ct).ConfigureAwait(false);
        }
        catch
        {
            // M8: whatever ended the open (a cancel, an error no branch below names, the forward failing to start), the
            // client and its key file go with it; a tunnel that opened owns them from then on.
            try { client.Dispose(); } catch { /* already gone */ }
            DisposeAll(owned);
            throw;
        }
    }

    async Task<Tunnel> ConnectAndForwardAsync(Profile p, SshSettings s, int port, SshClient client, List<IDisposable> owned, string targetHost, int targetPort, string key,
        CancellationToken ct)
    {
        SshHostKey? untrusted = null;
        client.HostKeyReceived += (_, e) =>
        {
            var (verdict, previous) = known.Check(s.Host, port, e.HostKeyName, e.FingerPrintSHA256);
            if (verdict == HostKeyVerdict.Trusted)
            {
                e.CanTrust = true;
                return;
            }
            untrusted = new SshHostKey { Host = s.Host, Port = port, Algorithm = e.HostKeyName, Fingerprint = e.FingerPrintSHA256, PreviousFingerprint = previous };
            Presented.Record(untrusted);
            e.CanTrust = false;
        };
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (untrusted != null)
        {
            client.Dispose();
            log.LogInformation("SSH host key for {Host}:{Port} not trusted ({Message})", s.Host, port, ex.Message);
            throw untrusted.PreviousFingerprint == null
                ? new QuerithmException("sshHostKeyUnknown",
                    $"The SSH server {s.Host}:{port} is not trusted yet. Its {untrusted.Algorithm} key fingerprint is SHA256:{untrusted.Fingerprint}. Compare it with what the server's administrator gives you before trusting it.", untrusted)
                : new QuerithmException("sshHostKeyChanged",
                    $"The SSH server {s.Host}:{port} presented a different key than the one you trusted (trusted SHA256:{untrusted.PreviousFingerprint}, now SHA256:{untrusted.Fingerprint}). The server may have been reinstalled — or the connection is being intercepted. Nothing was sent.", untrusted);
        }
        catch (Exception ex) when (ex is SshAuthenticationException or SshPassPhraseNullOrEmptyException)
        {
            client.Dispose();
            throw new QuerithmException("sshAuth", $"SSH sign-in to {s.Username}@{s.Host}:{port} failed: {LogScrubber.Scrub(ex.Message)}");
        }
        catch (Exception ex) when (ex is SocketException or SshConnectionException or SshOperationTimeoutException or ProxyException or TimeoutException)
        {
            client.Dispose();
            throw new QuerithmException("sshConnect", $"Could not reach the SSH server {s.Host}:{port}: {LogScrubber.Scrub(ex.Message)}");
        }

        var forward = new ForwardedPortLocal("127.0.0.1", 0, targetHost, (uint)targetPort);
        var tunnel = new Tunnel { Client = client, Forward = forward, Key = key, ProfileId = p.Id, Owned = owned };
        // SSH.NET raises this before it opens the channel; throwing makes it close the accepted socket (nothing is forwarded).
        forward.RequestReceived += (_, e) => Admit(tunnel, e.OriginatorHost, e.OriginatorPort);
        forward.Exception += (_, e) => log.LogDebug("SSH forward {Key}: {Message}", key, LogScrubber.Scrub(e.Exception.Message));
        client.ErrorOccurred += (_, e) =>
        {
            tunnel.Dead = true;
            log.LogWarning("SSH tunnel to {Host} closed: {Message}", s.Host, LogScrubber.Scrub(e.Exception.Message));
        };
        try
        {
            client.AddForwardedPort(forward);
            forward.Start();
        }
        catch
        {
            tunnel.Dispose();
            throw;
        }
        log.LogInformation("SSH tunnel {User}@{Host}:{Port} → {Target}:{TargetPort} on {Local}", s.Username, s.Host, port, targetHost, targetPort, tunnel.Local);
        return tunnel;
    }

    /// <summary>
    /// PT5-5: what SSH.NET offers by default minus SHA-1 key exchange, ssh-rsa / ssh-dss host keys (SHA-1 signatures; an
    /// RSA key is still accepted through rsa-sha2-256 / -512), CBC and RC4 ciphers, SHA-1 / MD5 MACs and compression (a
    /// MITM picks the weakest both sides offer). What is left (curve25519 / ECDH / DH group14-sha256+ key exchange,
    /// Ed25519 / ECDSA / RSA-SHA2 host keys, AES-CTR / AES-GCM / ChaCha20-Poly1305, HMAC-SHA2) is what OpenSSH 8.8+ offers.
    /// </summary>
    internal static ConnectionInfo Harden(ConnectionInfo info)
    {
        static void Drop<T>(IOrderedDictionary<string, T> algorithms, Func<string, bool> weak)
        {
            foreach (var name in algorithms.Keys.Where(weak).ToList()) algorithms.Remove(name);
        }
        Drop(info.KeyExchangeAlgorithms, a => a.EndsWith("-sha1", StringComparison.Ordinal) || a.Contains("sha1@", StringComparison.Ordinal) || a.StartsWith("diffie-hellman-group1-", StringComparison.Ordinal));
        Drop(info.HostKeyAlgorithms, a => a.StartsWith("ssh-rsa", StringComparison.Ordinal) || a.StartsWith("ssh-dss", StringComparison.Ordinal));
        Drop(info.Encryptions, a => a.EndsWith("-cbc", StringComparison.Ordinal) || a.Contains("-cbc@", StringComparison.Ordinal) || a.StartsWith("arcfour", StringComparison.Ordinal) || a.StartsWith("3des", StringComparison.Ordinal));
        Drop(info.HmacAlgorithms, a => a.StartsWith("hmac-sha1", StringComparison.Ordinal) || a.StartsWith("hmac-md5", StringComparison.Ordinal) || a.StartsWith("hmac-ripemd", StringComparison.Ordinal));
        Drop(info.CompressionAlgorithms, a => a != "none");
        return info;
    }

    static AuthenticationMethod[] Authentication(SshSettings s, string? secret, List<IDisposable> owned)
    {
        switch (s.Auth)
        {
            case SshAuthKind.Password:
            {
                if (string.IsNullOrEmpty(secret)) throw new QuerithmException("sshNeedsSecret", "The SSH password is not loaded. Enter it to connect.");
                var interactive = new KeyboardInteractiveAuthenticationMethod(s.Username);
                interactive.AuthenticationPrompt += (_, e) =>
                {
                    foreach (var prompt in e.Prompts) if (prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase)) prompt.Response = secret;
                };
                owned.Add(interactive);
                var password = new PasswordAuthenticationMethod(s.Username, secret);
                owned.Add(password);
                return [password, interactive];
            }
            case SshAuthKind.PrivateKey:
            {
                // A client given its ConnectionInfo does not own it: the methods and the key file are disposed with the tunnel.
                var file = LoadKey(s.KeyPath, secret);
                owned.Add(file);
                Created.Value?.Invoke(file);
                var method = new PrivateKeyAuthenticationMethod(s.Username, file);
                owned.Add(method);
                return [method];
            }
            default:
                throw new QuerithmException("sshAgent", "Signing in through an SSH agent is not supported yet. Choose a key file or a password for the tunnel.");
        }
    }

    /// <summary>The user-picked key file: an absolute path to a small regular file. Its content is never echoed.</summary>
    static PrivateKeyFile LoadKey(string? path, string? passphrase)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw QuerithmException.Invalid("Choose the SSH key file (an absolute path).");
        var info = new FileInfo(path);
        if (!info.Exists) throw new QuerithmException("sshKey", $"The SSH key file {Path.GetFileName(path)} does not exist.");
        if (info.Length > 256 * 1024) throw new QuerithmException("sshKey", $"{Path.GetFileName(path)} is too large to be an SSH private key.");
        QuerithmException NeedsPassphrase() => new("sshNeedsSecret", $"The SSH key {Path.GetFileName(path)} is protected by a passphrase. Enter it to connect.");
        QuerithmException WrongPassphrase() => new("sshKey", $"The SSH key {Path.GetFileName(path)} could not be used: the passphrase is wrong, or the key is damaged or in a format that is not supported.");
        bool encrypted;
        try { encrypted = EncryptedPem(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new QuerithmException("sshKey", $"The SSH key {Path.GetFileName(path)} could not be used: {LogScrubber.Scrub(ex.Message)}");
        }
        // An encrypted PEM key says so in its header: without a passphrase it is never decrypted with an empty one, whose
        // result was garbage that failed in whichever parser met it first (CI: "sshKey" instead of the passphrase prompt).
        if (encrypted && string.IsNullOrEmpty(passphrase)) throw NeedsPassphrase();
        try
        {
            return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(path) : new PrivateKeyFile(path, passphrase);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            throw NeedsPassphrase();
        }
        // An encrypted PKCS#8 or legacy PEM ("ssh-keygen -m PEM") key decrypted with no or the wrong passphrase: the cipher
        // reports bad padding ("pad block corrupted", "Padding is invalid…"), which says nothing to the user. About one wrong
        // passphrase in 256 decrypts to bytes whose padding happens to look valid: the garbage then fails the key's ASN.1
        // parse (AsnContentException, seen on CI) instead.
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or Org.BouncyCastle.Crypto.CryptoException or System.Formats.Asn1.AsnContentException)
        {
            throw string.IsNullOrEmpty(passphrase) ? NeedsPassphrase() : WrongPassphrase();
        }
        catch (Exception ex) when (ex is SshException or InvalidOperationException or ArgumentException or FormatException or NotSupportedException or IOException)
        {
            // An encrypted key decrypted with the wrong passphrase can fail any of these parsers too (garbage bytes).
            if (encrypted) throw WrongPassphrase();
            // Unsupported format: the message names the problem, never the key.
            throw new QuerithmException("sshKey", $"The SSH key {Path.GetFileName(path)} could not be used: {LogScrubber.Scrub(ex.Message)}");
        }
    }

    /// <summary>
    /// An encrypted PEM key: PKCS#8 ("BEGIN ENCRYPTED PRIVATE KEY") or legacy OpenSSL ("Proc-Type: 4,ENCRYPTED"). OpenSSH-format
    /// keys keep it inside their body; SSH.NET reports those itself (SshPassPhraseNullOrEmptyException).
    /// </summary>
    static bool EncryptedPem(string path)
    {
        foreach (var line in File.ReadLines(path).Take(4))
            if (line.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal) || line.StartsWith("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>Lets a connection to the forward through, or throws: before a channel to the server opens for it.</summary>
    internal void Admit(Tunnel t, string host, uint port)
    {
        var client = PeerOwnership.Endpoint(host, port);
        var allowed = client != null && IPAddress.IsLoopback(client.Address) && (IsOwn(client, t.Local) ?? t.TakeTicket());
        if (allowed) return;
        Interlocked.Increment(ref t.Refused);
        log.LogWarning("SSH forward {Local}: refused a connection from {Host}:{Port} that did not come from Querithm", t.Local, host, port);
        throw new SocketException((int)SocketError.ConnectionRefused);
    }

    /// <summary>Tests: tracks a tunnel made without a bastion, so what closes it can be observed.</summary>
    internal void Track(Tunnel t) => _tunnels[t.Key] = t;

    /// <summary>Closes the profile's tunnels (profile changed or deleted, or disconnected).</summary>
    public void Close(string profileId)
    {
        foreach (var (key, t) in _tunnels.Where(kv => kv.Value.ProfileId == profileId).ToList())
        {
            _tunnels.TryRemove(key, out _);
            t.Dispose();
        }
    }

    /// <summary>Closes the tunnels no connection runs or opens through, but for those of the profiles <paramref name="keep"/> names (a tab is open).</summary>
    internal void CloseUnused(Func<string, bool> keep)
    {
        foreach (var (key, t) in _tunnels)
        {
            if (keep(t.ProfileId) || !t.TryRetire()) continue;
            _tunnels.TryRemove(new KeyValuePair<string, Tunnel>(key, t));
            t.Dispose();
            log.LogInformation("SSH tunnel for {Profile} closed: nothing uses it any more", t.ProfileId);
        }
    }

    public ValueTask DisposeAsync()
    {
        foreach (var t in _tunnels.Values) t.Dispose();
        _tunnels.Clear();
        return ValueTask.CompletedTask;
    }
}
