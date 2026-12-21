using System.Buffers.Binary;
using System.Text;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// Parsed RFC 1035 DNS wire-format query header and primary question record.
/// </summary>
public readonly record struct ParsedDnsQuery(
    ushort TransactionId,
    ushort Flags,
    string QueryName,
    ushort QueryType,
    ushort QueryClass,
    int QuestionEndOffset);

/// <summary>
/// Safe, zero-dependency RFC 1035 DNS wire-protocol parser and sinkhole response builder.
/// </summary>
public static class DnsWirePacket
{
    public const ushort TypeA = 1;
    public const ushort TypeAaaa = 28;
    public const ushort ClassIn = 1;

    private const int HeaderLength = 12;
    private const uint SinkholeTtlSeconds = 30;

    public static bool TryParseQuery(ReadOnlySpan<byte> packet, out ParsedDnsQuery query)
    {
        query = default;
        if (packet.Length < HeaderLength + 5)
        {
            return false;
        }

        ushort txId = BinaryPrimitives.ReadUInt16BigEndian(packet[0..2]);
        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);

        // Must be a standard query (QR bit == 0) with at least 1 question
        if ((flags & 0x8000) != 0 || qdCount == 0)
        {
            return false;
        }

        int offset = HeaderLength;
        if (!TryReadDomainName(packet, ref offset, out string domainName))
        {
            return false;
        }

        if (offset + 4 > packet.Length)
        {
            return false;
        }

        ushort qType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
        ushort qClass = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
        int questionEnd = offset + 4;

        query = new ParsedDnsQuery(
            TransactionId: txId,
            Flags: flags,
            QueryName: domainName,
            QueryType: qType,
            QueryClass: qClass,
            QuestionEndOffset: questionEnd);
        return true;
    }

    /// <summary>
    /// Builds an immediate sinkhole DNS response:
    /// - Type A (IN)    -> NOERROR with 0.0.0.0 (TTL 30s)
    /// - Type AAAA (IN) -> NOERROR with :: (TTL 30s)
    /// - All other types (e.g. HTTPS/SVCB type 65) -> NXDOMAIN (RCODE 3) so browsers abort connection/DoH upgrade immediately.
    /// </summary>
    public static byte[] BuildBlockedResponse(ReadOnlySpan<byte> requestPacket, ParsedDnsQuery query)
    {
        ReadOnlySpan<byte> questionSlice = requestPacket.Slice(HeaderLength, query.QuestionEndOffset - HeaderLength);
        bool returnIpv4Zero = query.QueryClass == ClassIn && query.QueryType == TypeA;
        bool returnIpv6Zero = query.QueryClass == ClassIn && query.QueryType == TypeAaaa;

        // Copy RD (Recursion Desired, 0x0100) from client flags; set QR=1 (0x8000) and RA=1 (0x0080)
        ushort rdBit = (ushort)(query.Flags & 0x0100);

        if (!returnIpv4Zero && !returnIpv6Zero)
        {
            // RCODE = 3 (NXDOMAIN), ANCOUNT = 0
            byte[] nxResponse = new byte[HeaderLength + questionSlice.Length];
            BinaryPrimitives.WriteUInt16BigEndian(nxResponse.AsSpan(0, 2), query.TransactionId);
            BinaryPrimitives.WriteUInt16BigEndian(nxResponse.AsSpan(2, 2), (ushort)(0x8080 | rdBit | 0x0003));
            BinaryPrimitives.WriteUInt16BigEndian(nxResponse.AsSpan(4, 2), 1); // QDCOUNT = 1
            questionSlice.CopyTo(nxResponse.AsSpan(HeaderLength));
            return nxResponse;
        }

        int rdataLength = returnIpv4Zero ? 4 : 16;
        // Answer record: 2-byte compression pointer (0xC00C) + 2-byte TYPE + 2-byte CLASS + 4-byte TTL + 2-byte RDLENGTH + RDATA
        int answerLength = 12 + rdataLength;
        byte[] response = new byte[HeaderLength + questionSlice.Length + answerLength];

        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), query.TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), (ushort)(0x8080 | rdBit)); // QR=1, RA=1, RCODE=0
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4, 2), 1); // QDCOUNT = 1
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6, 2), 1); // ANCOUNT = 1

        questionSlice.CopyTo(response.AsSpan(HeaderLength));

        int ansOffset = HeaderLength + questionSlice.Length;
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(ansOffset, 2), 0xC00C); // Pointer to offset 12 (QNAME)
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(ansOffset + 2, 2), query.QueryType);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(ansOffset + 4, 2), ClassIn);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(ansOffset + 6, 4), SinkholeTtlSeconds);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(ansOffset + 10, 2), (ushort)rdataLength);
        // Remaining RDATA bytes are already zero-initialized (0.0.0.0 or ::)

        return response;
    }

    public static byte[] BuildServFailResponse(ReadOnlySpan<byte> requestPacket, ParsedDnsQuery query)
    {
        ReadOnlySpan<byte> questionSlice = requestPacket.Slice(HeaderLength, query.QuestionEndOffset - HeaderLength);
        ushort rdBit = (ushort)(query.Flags & 0x0100);

        byte[] response = new byte[HeaderLength + questionSlice.Length];
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), query.TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), (ushort)(0x8080 | rdBit | 0x0002)); // RCODE=2 SERVFAIL
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4, 2), 1);
        questionSlice.CopyTo(response.AsSpan(HeaderLength));
        return response;
    }

    /// <summary>
    /// Clones a cached DNS wire response packet and patches its 2-byte Transaction ID to match the incoming client query.
    /// </summary>
    public static byte[] CloneWithTransactionId(ReadOnlySpan<byte> cachedPacket, ushort transactionId)
    {
        byte[] clone = cachedPacket.ToArray();
        if (clone.Length >= 2)
        {
            BinaryPrimitives.WriteUInt16BigEndian(clone.AsSpan(0, 2), transactionId);
        }
        return clone;
    }

    /// <summary>
    /// Extracts the minimum Answer/Authority TTL from a cacheable DNS response (NOERROR or NXDOMAIN)
    /// and clamps it strictly between <paramref name="minTtlSeconds"/> (30s) and <paramref name="maxTtlSeconds"/> (300s).
    /// Returns false for error responses (SERVFAIL, REFUSED, FORMERR) or truncated responses (TC=1).
    /// </summary>
    public static bool TryExtractCacheableTtlSeconds(
        ReadOnlySpan<byte> responsePacket,
        out int clampedTtlSeconds,
        int minTtlSeconds = 30,
        int maxTtlSeconds = 300)
    {
        clampedTtlSeconds = 0;
        if (responsePacket.Length < HeaderLength)
        {
            return false;
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(responsePacket[2..4]);
        bool isResponse = (flags & 0x8000) != 0;
        bool isTruncated = (flags & 0x0200) != 0;
        int rcode = flags & 0x000F;

        // Only cache non-truncated NOERROR (0) or NXDOMAIN (3) responses; never cache SERVFAIL/REFUSED
        if (!isResponse || isTruncated || (rcode != 0 && rcode != 3))
        {
            return false;
        }

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(responsePacket[4..6]);
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(responsePacket[6..8]);
        ushort nsCount = BinaryPrimitives.ReadUInt16BigEndian(responsePacket[8..10]);

        int offset = HeaderLength;
        for (int i = 0; i < qdCount; i++)
        {
            if (!TrySkipDomainName(responsePacket, ref offset) || offset + 4 > responsePacket.Length)
            {
                return false;
            }
            offset += 4; // QTYPE + QCLASS
        }

        uint? minTtl = null;
        int rrRecordsToInspect = anCount + nsCount;
        for (int i = 0; i < rrRecordsToInspect; i++)
        {
            if (!TrySkipDomainName(responsePacket, ref offset) || offset + 10 > responsePacket.Length)
            {
                break;
            }

            ushort rrType = BinaryPrimitives.ReadUInt16BigEndian(responsePacket.Slice(offset, 2));
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(responsePacket.Slice(offset + 4, 4));
            ushort rdLen = BinaryPrimitives.ReadUInt16BigEndian(responsePacket.Slice(offset + 8, 2));
            offset += 10 + rdLen;

            if (offset > responsePacket.Length)
            {
                break;
            }

            // Skip EDNS0 OPT pseudo-RR (Type 41) whose TTL field carries extended RCODE/flags, not a cache TTL
            if (rrType == 41)
            {
                continue;
            }

            minTtl = minTtl.HasValue ? Math.Min(minTtl.Value, ttl) : ttl;
        }

        int rawTtl = minTtl.HasValue
            ? (int)Math.Min(minTtl.Value, (uint)int.MaxValue)
            : 60; // Default 60s for empty NODATA/NXDOMAIN without SOA TTL

        clampedTtlSeconds = Math.Clamp(rawTtl, minTtlSeconds, maxTtlSeconds);
        return true;
    }

    private static bool TrySkipDomainName(ReadOnlySpan<byte> packet, ref int offset)
    {
        int safety = 0;
        while (offset < packet.Length && ++safety <= 128)
        {
            byte len = packet[offset];
            if (len == 0)
            {
                offset++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length)
                {
                    return false;
                }
                offset += 2;
                return true;
            }
            if ((len & 0xC0) != 0 || offset + 1 + len > packet.Length)
            {
                return false;
            }
            offset += 1 + len;
        }
        return false;
    }

    private static bool TryReadDomainName(ReadOnlySpan<byte> packet, ref int offset, out string domainName)
    {
        domainName = string.Empty;
        var sb = new StringBuilder(64);
        int cursor = offset;
        bool jumped = false;
        int jumpCount = 0;

        while (cursor < packet.Length)
        {
            byte len = packet[cursor];
            if (len == 0)
            {
                if (!jumped)
                {
                    offset = cursor + 1;
                }
                domainName = sb.ToString();
                return true;
            }

            // Compression pointer: top two bits 11 (0xC0)
            if ((len & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= packet.Length || ++jumpCount > 8)
                {
                    return false;
                }

                int pointer = ((len & 0x3F) << 8) | packet[cursor + 1];
                if (pointer < HeaderLength || pointer >= packet.Length)
                {
                    return false;
                }

                if (!jumped)
                {
                    offset = cursor + 2;
                    jumped = true;
                }

                cursor = pointer;
                continue;
            }

            // Standard label (max 63 octets)
            if ((len & 0xC0) != 0 || len > 63 || cursor + 1 + len > packet.Length)
            {
                return false;
            }

            if (sb.Length > 0)
            {
                sb.Append('.');
            }

            if (sb.Length + len > 253)
            {
                return false;
            }

            for (int i = 0; i < len; i++)
            {
                char c = (char)packet[cursor + 1 + i];
                if ((uint)(c - 'A') <= ('Z' - 'A'))
                {
                    c = (char)(c | 0x20);
                }
                sb.Append(c);
            }

            cursor += 1 + len;
        }

        return false;
    }
}
