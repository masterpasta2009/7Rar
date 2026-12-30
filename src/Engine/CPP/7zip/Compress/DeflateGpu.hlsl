// DeflateGpu.hlsl : searches for the longest match for each position of data.
// Each thread group works with one chunk of 64 KB. Matches never cross the start of chunk.

ByteAddressBuffer Src : register(t0);
RWStructuredBuffer<uint> Prev : register(u0);    // hash chains: (position + 1) in chunk
RWStructuredBuffer<uint> Matches : register(u1); // (len << 16) | distance

cbuffer Params : register(b0)
{
  uint DataSize;
  uint FirstChunk;
  uint Depth;
  uint NiceLen;
};

#define CHUNK 65536
#define WAVE  256
#define HASH_BITS 13

groupshared uint Table[1 << HASH_BITS];

uint Load4(uint a)
{
  const uint2 v = Src.Load2(a & ~3);
  const uint s = (a & 3) * 8;
  return s == 0 ? v.x : (v.x >> s) | (v.y << (32 - s));
}

uint MatchLen(uint a, uint b, uint maxLen)
{
  uint len = 0;
  while (len < maxLen)
  {
    const uint x = Load4(a + len) ^ Load4(b + len);
    if (x != 0)
    {
      len += firstbitlow(x) >> 3;
      break;
    }
    len += 4;
  }
  return min(len, maxLen);
}

[numthreads(WAVE, 1, 1)]
void main(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID)
{
  const uint base = (FirstChunk + group.x) * CHUNK;
  const uint size = min(CHUNK, DataSize - base);

  for (uint i = thread.x; i < (1 << HASH_BITS); i += WAVE)
    Table[i] = 0;
  GroupMemoryBarrierWithGroupSync();

  // Positions of one wave don't see each other. All previous waves are already in the table.
  for (uint wave = 0; wave < CHUNK; wave += WAVE)
  {
    const uint pos = wave + thread.x;
    const uint maxLen = pos < size ? min(258, size - pos) : 0;
    uint hash = 0;
    uint cand = 0;
    if (maxLen >= 4)
    {
      hash = (Load4(base + pos) * 2654435761u) >> (32 - HASH_BITS);
      cand = Table[hash];
      Prev[base + pos] = cand;
    }
    GroupMemoryBarrierWithGroupSync();
    if (maxLen >= 4)
      InterlockedMax(Table[hash], pos + 1);
    AllMemoryBarrierWithGroupSync();

    if (maxLen != 0)
    {
      uint best = 3;
      uint dist = 0;
      if (maxLen >= 4)
      {
        if (pos != 0)
        {
          const uint len = MatchLen(base + pos - 1, base + pos, maxLen);
          if (len > best)
          {
            best = len;
            dist = 1;
          }
        }
        for (uint n = 0; n < Depth && cand != 0 && best < NiceLen && best < maxLen; n++)
        {
          const uint q = cand - 1;
          if (pos - q > 32768)
            break;
          if (Load4(base + q + best - 3) == Load4(base + pos + best - 3))
          {
            const uint len = MatchLen(base + q, base + pos, maxLen);
            if (len > best)
            {
              best = len;
              dist = pos - q;
            }
          }
          cand = Prev[base + q];
        }
      }
      Matches[base + pos] = dist == 0 ? 0 : (best << 16) | dist;
    }
  }
}
