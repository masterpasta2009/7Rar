// ReedSolomon.cpp

#include "../../Common/Common.h"

#include <immintrin.h>
#include <string.h>

#include "../../../C/CpuArch.h"

#include "../../Windows/ParallelFor.h"

#include "ReedSolomon.h"

namespace NRecovery {

static Byte g_Exp[512];
static Byte g_Log[256];
// products for low and high 4 bits of source byte
static __declspec(align(32)) Byte g_Nibbles[256][32];

static Byte Mul(unsigned a, unsigned b) { return (a && b) ? g_Exp[g_Log[a] + g_Log[b]] : (Byte)0; }
static Byte Inv(unsigned a) { return g_Exp[255 - g_Log[a]]; }

// x_j = 255 - j, y_i = i. These sets don't intersect, if (numData + numParity <= 255)
static Byte Coef(unsigned parity, unsigned data) { return Inv((255 - parity) ^ data); }

typedef void (*Func_MulAdd)(Byte *dest, const Byte *src, unsigned c, size_t size);

static void MulAdd_Scalar(Byte *dest, const Byte *src, unsigned c, size_t size)
{
  const Byte *t = g_Nibbles[c];
  for (size_t i = 0; i < size; i++)
    dest[i] = (Byte)(dest[i] ^ t[src[i] & 15] ^ t[16 + (src[i] >> 4)]);
}

static void MulAdd_Avx2(Byte *dest, const Byte *src, unsigned c, size_t size)
{
  const __m256i lo = _mm256_broadcastsi128_si256(_mm_load_si128((const __m128i *)g_Nibbles[c]));
  const __m256i hi = _mm256_broadcastsi128_si256(_mm_load_si128((const __m128i *)(g_Nibbles[c] + 16)));
  const __m256i mask = _mm256_set1_epi8(15);
  size_t i = 0;
  for (; i + 32 <= size; i += 32)
  {
    const __m256i s = _mm256_loadu_si256((const __m256i *)(src + i));
    const __m256i r = _mm256_xor_si256(
        _mm256_shuffle_epi8(lo, _mm256_and_si256(s, mask)),
        _mm256_shuffle_epi8(hi, _mm256_and_si256(_mm256_srli_epi64(s, 4), mask)));
    _mm256_storeu_si256((__m256i *)(dest + i), _mm256_xor_si256(r, _mm256_loadu_si256((const __m256i *)(dest + i))));
  }
  _mm256_zeroupper();
  MulAdd_Scalar(dest + i, src + i, c, size - i);
}

static Func_MulAdd g_MulAdd;

static const struct CInit
{
  CInit()
  {
    unsigned x = 1;
    for (unsigned i = 0; i < 255; i++)
    {
      g_Exp[i] = g_Exp[i + 255] = (Byte)x;
      g_Log[x] = (Byte)i;
      x <<= 1;
      if (x & 0x100)
        x ^= 0x11D;
    }
    for (unsigned c = 0; c < 256; c++)
      for (unsigned i = 0; i < 16; i++)
      {
        g_Nibbles[c][i] = Mul(c, i);
        g_Nibbles[c][16 + i] = Mul(c, i << 4);
      }
    g_MulAdd = CPU_IsSupported_AVX2() ? MulAdd_Avx2 : MulAdd_Scalar;
  }
} g_Init;


static const size_t kChunk = 1 << 14; // it fits to L1 cache

// out[j] ^= sum(coefs[j][i] * in[i])
static void MulAddMatrix(const std::vector<const Byte *> &in, const std::vector<Byte *> &out,
    const std::vector<std::vector<Byte>> &coefs, size_t size)
{
  NWindows::ParallelFor((size + kChunk - 1) / kChunk, [&](size_t chunk)
  {
    const size_t pos = chunk * kChunk;
    const size_t cur = size - pos < kChunk ? size - pos : kChunk;
    for (size_t i = 0; i < in.size(); i++)
      for (size_t j = 0; j < out.size(); j++)
        if (coefs[j][i])
          g_MulAdd(out[j] + pos, in[i] + pos, coefs[j][i], cur);
  });
}


void Encode(const std::vector<const Byte *> &data, const std::vector<Byte *> &parity, size_t size)
{
  std::vector<std::vector<Byte>> coefs(parity.size(), std::vector<Byte>(data.size()));
  for (unsigned j = 0; j < parity.size(); j++)
  {
    memset(parity[j], 0, size);
    for (unsigned i = 0; i < data.size(); i++)
      coefs[j][i] = Coef(j, i);
  }
  MulAddMatrix(data, parity, coefs, size);
}


bool Decode(const std::vector<Byte *> &data, const std::vector<unsigned> &lost,
    const std::vector<unsigned> &parityIdx, const std::vector<Byte *> &parity, size_t size)
{
  const size_t n = lost.size();
  if (n == 0)
    return true;
  if (parityIdx.size() < n)
    return false;

  // remove known data from parity blocks
  {
    std::vector<bool> isLost(data.size());
    for (const unsigned i : lost)
      isLost[i] = true;
    std::vector<const Byte *> in;
    std::vector<std::vector<Byte>> coefs(n);
    for (unsigned i = 0; i < data.size(); i++)
      if (!isLost[i])
      {
        in.push_back(data[i]);
        for (size_t j = 0; j < n; j++)
          coefs[j].push_back(Coef(parityIdx[j], i));
      }
    MulAddMatrix(in, std::vector<Byte *>(parity.begin(), parity.begin() + (ptrdiff_t)n), coefs, size);
  }

  // invert the matrix for lost blocks (Gauss-Jordan)
  std::vector<std::vector<Byte>> a(n, std::vector<Byte>(n)), inv(n, std::vector<Byte>(n));
  for (size_t j = 0; j < n; j++)
  {
    inv[j][j] = 1;
    for (size_t i = 0; i < n; i++)
      a[j][i] = Coef(parityIdx[j], lost[i]);
  }
  for (size_t c = 0; c < n; c++)
  {
    size_t p = c;
    while (p < n && a[p][c] == 0)
      p++;
    if (p == n)
      return false; // it's impossible for Cauchy matrix
    std::swap(a[p], a[c]);
    std::swap(inv[p], inv[c]);
    const unsigned k = Inv(a[c][c]);
    for (size_t i = 0; i < n; i++)
    {
      a[c][i] = Mul(a[c][i], k);
      inv[c][i] = Mul(inv[c][i], k);
    }
    for (size_t j = 0; j < n; j++)
    {
      const unsigned f = a[j][c];
      if (j == c || f == 0)
        continue;
      for (size_t i = 0; i < n; i++)
      {
        a[j][i] = (Byte)(a[j][i] ^ Mul(a[c][i], f));
        inv[j][i] = (Byte)(inv[j][i] ^ Mul(inv[c][i], f));
      }
    }
  }

  std::vector<Byte *> out;
  for (const unsigned i : lost)
  {
    memset(data[i], 0, size);
    out.push_back(data[i]);
  }
  MulAddMatrix(std::vector<const Byte *>(parity.begin(), parity.begin() + (ptrdiff_t)n), out, inv, size);
  return true;
}

}
