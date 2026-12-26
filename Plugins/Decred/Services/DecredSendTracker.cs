using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace BTCPayServer.Plugins.Decred.Services;

public enum DecredSendAcquireResult
{
    Acquired,
    AccountBusy,
    DuplicateSubmission
}

// Prevents concurrent duplicate sends from the same wallet account and rejects
// replays of an already-submitted WalletSend form token.
public sealed class DecredSendTracker
{
    const int MaxTrackedTokens = 256;

    readonly ConcurrentDictionary<string, SemaphoreSlim> _accountLocks = new(StringComparer.Ordinal);
    readonly object _tokenLock = new();
    readonly HashSet<string> _consumedTokens = new(StringComparer.Ordinal);
    readonly Queue<string> _consumedOrder = new();
    readonly HashSet<string> _inFlightTokens = new(StringComparer.Ordinal);

    public string IssueSubmissionToken() => Guid.NewGuid().ToString("N");

    public DecredSendAcquireResult TryAcquire(
        string cryptoCode, string accountName, string? submissionToken, out IDisposable? lease)
    {
        lease = null;
        var token = string.IsNullOrWhiteSpace(submissionToken) ? null : submissionToken.Trim();

        if (token != null)
        {
            lock (_tokenLock)
            {
                if (_consumedTokens.Contains(token) || !_inFlightTokens.Add(token))
                    return DecredSendAcquireResult.DuplicateSubmission;
            }
        }

        var accountKey = $"{cryptoCode.ToUpperInvariant()}:{accountName}";
        var semaphore = _accountLocks.GetOrAdd(accountKey, _ => new SemaphoreSlim(1, 1));
        if (!semaphore.Wait(0))
        {
            if (token != null)
            {
                lock (_tokenLock)
                    _inFlightTokens.Remove(token);
            }
            return DecredSendAcquireResult.AccountBusy;
        }

        lease = new Lease(this, semaphore, token);
        return DecredSendAcquireResult.Acquired;
    }

    public void MarkTokenConsumed(string? submissionToken)
    {
        var token = string.IsNullOrWhiteSpace(submissionToken) ? null : submissionToken.Trim();
        if (token == null)
            return;

        lock (_tokenLock)
        {
            if (!_consumedTokens.Add(token))
                return;

            _consumedOrder.Enqueue(token);
            while (_consumedOrder.Count > MaxTrackedTokens)
                _consumedTokens.Remove(_consumedOrder.Dequeue());
        }
    }

    void Release(SemaphoreSlim semaphore, string? token)
    {
        if (token != null)
        {
            lock (_tokenLock)
                _inFlightTokens.Remove(token);
        }
        semaphore.Release();
    }

    sealed class Lease(DecredSendTracker owner, SemaphoreSlim semaphore, string? token) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(semaphore, token);
        }
    }
}
