using System;

namespace Siua.Core.Xxt;

internal sealed class XxtChapterRecoveryGuard
{
    private string? _recoveredIdentity;

    public bool TryBegin(string identity)
    {
        if (string.IsNullOrWhiteSpace(identity))
            throw new ArgumentException("章节标识不能为空。", nameof(identity));
        if (string.Equals(_recoveredIdentity, identity, StringComparison.Ordinal))
            return false;
        _recoveredIdentity = identity;
        return true;
    }

    public void Reset() => _recoveredIdentity = null;
}
