/* DeflateGpu.cpp

GPU searches for the matches for all positions, and CPU threads parse them and write Huffman codes.
Data is divided to chunks of 64 KB. Each chunk is compressed independently. So the compression ratio is lower
than the ratio of usual Deflate encoder, but all chunks can be processed at the same time.

If there is no GPU, or if there was an error in GPU, the same matches are searched by CPU.
*/

#include "StdAfx.h"

#include <d3d11.h>
#include <dxgi1_6.h>

#include <algorithm>
#include <future>
#include <mutex>
#include <vector>

#include "../../../C/HuffEnc.h"

#include "../../Common/ComTry.h"

#include "../../Windows/ParallelFor.h"

#include "../Common/StreamUtils.h"

#include "DeflateGpu.h"
#include "DeflateGpuShader.h" // it's created from DeflateGpu.hlsl

#undef min
#undef max

namespace NCompress {
namespace NDeflate {
namespace NGpu {

static const UInt32 kChunkSize = 1 << 16;
static const UInt32 kBatchSize = 1 << 24;
// Windows resets the driver, if one dispatch works more than 2 seconds
static const UInt32 kChunksPerDispatch = 64;
static const UInt32 kPadding = 16; // the shader can read some bytes after the end of data

typedef std::vector<Byte> CBytes;
typedef std::vector<UInt32> CMatches; // (len << 16) | distance

// It must be same as in DeflateGpu.hlsl
struct CShaderParams
{
  UInt32 DataSize;
  UInt32 FirstChunk;
  UInt32 Depth;
  UInt32 NiceLen;
};


class CMatchFinder
{
  std::mutex _mutex;
  bool _failed;
  CMyComPtr<ID3D11Device> _device;
  CMyComPtr<ID3D11DeviceContext> _context;
  CMyComPtr<ID3D11ComputeShader> _shader;
  CMyComPtr<ID3D11Buffer> _params, _src, _prev, _matches, _staging;
  CMyComPtr<ID3D11ShaderResourceView> _srcView;
  CMyComPtr<ID3D11UnorderedAccessView> _prevView, _matchesView;

  HRESULT CreateBuffer(UInt32 size, UINT bind, UINT misc, UINT stride, ID3D11Buffer **buf)
  {
    D3D11_BUFFER_DESC d = {};
    d.ByteWidth = size;
    d.BindFlags = bind;
    d.MiscFlags = misc;
    d.StructureByteStride = stride;
    if (bind == 0)
    {
      d.Usage = D3D11_USAGE_STAGING;
      d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    }
    return _device->CreateBuffer(&d, NULL, buf);
  }

  HRESULT RunLocked(const CBytes &data, UInt32 size, UInt32 depth, UInt32 niceLen, CMatches &matches);
public:
  CMatchFinder(): _failed(false) {}
  HRESULT Init();

  // false: the results are not defined, and GPU will not be used later
  bool Run(const CBytes &data, UInt32 size, UInt32 depth, UInt32 niceLen, CMatches &matches)
  {
    std::lock_guard<std::mutex> lock(_mutex);
    if (!_failed && RunLocked(data, size, depth, niceLen, matches) != S_OK)
      _failed = true;
    return !_failed;
  }
};


HRESULT CMatchFinder::Init()
{
  // The libraries are loaded only here, because another users of 7z.dll don't need them
  const HMODULE dxgi = ::LoadLibraryExW(L"dxgi.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
  const HMODULE d3d = ::LoadLibraryExW(L"d3d11.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
  if (!dxgi || !d3d)
    return E_FAIL;
  typedef HRESULT (WINAPI *Func_CreateDXGIFactory1)(REFIID, void **);
  const Func_CreateDXGIFactory1 createFactory = (Func_CreateDXGIFactory1)(void *)
      ::GetProcAddress(dxgi, "CreateDXGIFactory1");
  const PFN_D3D11_CREATE_DEVICE createDevice = (PFN_D3D11_CREATE_DEVICE)(void *)
      ::GetProcAddress(d3d, "D3D11CreateDevice");
  if (!createFactory || !createDevice)
    return E_FAIL;

  CMyComPtr<IDXGIFactory6> factory;
  RINOK(createFactory(__uuidof(IDXGIFactory6), (void **)&factory))
  CMyComPtr<IDXGIAdapter1> adapter;
  for (UINT i = 0;; i++)
  {
    adapter.Release();
    RINOK(factory->EnumAdapterByGpuPreference(i, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE,
        __uuidof(IDXGIAdapter1), (void **)&adapter))
    DXGI_ADAPTER_DESC1 desc;
    RINOK(adapter->GetDesc1(&desc))
    if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0)
      break;
  }
  const D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
  RINOK(createDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, NULL, 0, &level, 1,
      D3D11_SDK_VERSION, &_device, NULL, &_context))
  RINOK(_device->CreateComputeShader(g_DeflateGpuShader, sizeof(g_DeflateGpuShader), NULL, &_shader))

  RINOK(CreateBuffer(sizeof(CShaderParams), D3D11_BIND_CONSTANT_BUFFER, 0, 0, &_params))
  RINOK(CreateBuffer(kBatchSize + kPadding, D3D11_BIND_SHADER_RESOURCE, D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS, 0, &_src))
  const UINT uav = D3D11_BIND_UNORDERED_ACCESS;
  RINOK(CreateBuffer(kBatchSize * 4, uav, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 4, &_prev))
  RINOK(CreateBuffer(kBatchSize * 4, uav, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 4, &_matches))
  RINOK(CreateBuffer(kBatchSize * 4, 0, 0, 0, &_staging))
  RINOK(_device->CreateUnorderedAccessView(_prev, NULL, &_prevView))
  RINOK(_device->CreateUnorderedAccessView(_matches, NULL, &_matchesView))
  D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
  sd.Format = DXGI_FORMAT_R32_TYPELESS;
  sd.ViewDimension = D3D11_SRV_DIMENSION_BUFFEREX;
  sd.BufferEx.NumElements = (kBatchSize + kPadding) / 4;
  sd.BufferEx.Flags = D3D11_BUFFEREX_SRV_FLAG_RAW;
  return _device->CreateShaderResourceView(_src, &sd, &_srcView);
}


HRESULT CMatchFinder::RunLocked(const CBytes &data, UInt32 size, UInt32 depth, UInt32 niceLen, CMatches &matches)
{
  D3D11_BOX box = { 0, 0, 0, (size + kPadding + 3) & ~(UINT)3, 1, 1 };
  if (box.right > kBatchSize + kPadding)
    box.right = kBatchSize + kPadding;
  _context->UpdateSubresource(_src, 0, &box, data.data(), 0, 0);
  _context->CSSetShader(_shader, NULL, 0);
  ID3D11Buffer *params = _params;
  _context->CSSetConstantBuffers(0, 1, &params);
  ID3D11ShaderResourceView *srv = _srcView;
  _context->CSSetShaderResources(0, 1, &srv);
  ID3D11UnorderedAccessView *uavs[2] = { _prevView, _matchesView };
  _context->CSSetUnorderedAccessViews(0, 2, uavs, NULL);

  const UInt32 numChunks = (size + kChunkSize - 1) / kChunkSize;
  for (UInt32 i = 0; i < numChunks; i += kChunksPerDispatch)
  {
    const CShaderParams p = { size, i, depth, niceLen };
    _context->UpdateSubresource(_params, 0, NULL, &p, 0, 0);
    _context->Dispatch(std::min(kChunksPerDispatch, numChunks - i), 1, 1);
    _context->Flush();
  }
  const D3D11_BOX outBox = { 0, 0, 0, size * 4, 1, 1 };
  _context->CopySubresourceRegion(_staging, 0, 0, 0, 0, _matches, 0, &outBox);
  D3D11_MAPPED_SUBRESOURCE map;
  RINOK(_context->Map(_staging, 0, D3D11_MAP_READ, 0, &map))
  memcpy(matches.data(), map.pData, (size_t)size * 4);
  _context->Unmap(_staging, 0);
  return _device->GetDeviceRemovedReason();
}


static std::shared_ptr<CMatchFinder> GetFinder()
{
  static std::mutex mutex;
  static std::weak_ptr<CMatchFinder> shared;
  std::lock_guard<std::mutex> lock(mutex);
  std::shared_ptr<CMatchFinder> p = shared.lock();
  if (!p)
  {
    p = std::make_shared<CMatchFinder>();
    if (p->Init() != S_OK)
      return nullptr;
    shared = p;
  }
  return p;
}


static UInt32 Load4(const Byte *p) { UInt32 v; memcpy(&v, p, 4); return v; }

static void FindMatches_Cpu(const Byte *data, UInt32 size, UInt32 depth, UInt32 niceLen, UInt32 *matches)
{
  const unsigned kHashBits = 13;
  std::vector<UInt32> table((size_t)1 << kHashBits), prev(size);
  for (UInt32 pos = 0; pos < size; pos++)
  {
    matches[pos] = 0;
    const UInt32 maxLen = std::min((UInt32)258, size - pos);
    if (maxLen < 4)
      continue;
    const Byte *cur = data + pos;
    UInt32 best = 3;
    const auto test = [&](UInt32 q)
    {
      const Byte *p = data + q;
      if (p[best] != cur[best])
        return;
      UInt32 len = 0;
      while (len < maxLen && p[len] == cur[len])
        len++;
      if (len > best)
      {
        best = len;
        matches[pos] = (len << 16) | (pos - q);
      }
    };
    if (pos != 0)
      test(pos - 1);
    UInt32 &head = table[(Load4(cur) * 2654435761u) >> (32 - kHashBits)];
    UInt32 cand = prev[pos] = head;
    head = pos + 1;
    for (UInt32 n = 0; n < depth && cand != 0 && best < niceLen && best < maxLen; n++)
    {
      if (pos - (cand - 1) > 32768)
        break;
      test(cand - 1);
      cand = prev[cand - 1];
    }
  }
}


static const unsigned kNumLitLen = 286;
static const unsigned kNumDist = 30;
static const unsigned kNumLevels = 19;

static const struct CTables
{
  Byte LenSlot[259];
  Byte DistSlot[512];
  UInt16 LenBase[29];
  Byte LenExtra[29];
  UInt16 DistBase[30];
  Byte DistExtra[30];

  CTables()
  {
    unsigned v = 3;
    for (unsigned i = 0; i < 29; i++)
    {
      LenExtra[i] = (Byte)(i < 8 || i == 28 ? 0 : i / 4 - 1);
      if (i == 28)
        v = 258;
      LenBase[i] = (UInt16)v;
      for (unsigned k = 0; k < (1u << LenExtra[i]) && v <= 258; k++)
        LenSlot[v++] = (Byte)i;
    }
    v = 1;
    for (unsigned i = 0; i < 30; i++)
    {
      DistExtra[i] = (Byte)(i < 4 ? 0 : i / 2 - 1);
      DistBase[i] = (UInt16)v;
      const unsigned end = v + (1u << DistExtra[i]);
      for (; v < end; v += (v <= 256 ? 1 : 128))
        DistSlot[DistIndex(v)] = (Byte)i;
    }
  }
  static unsigned DistIndex(unsigned dist) { dist--; return dist < 256 ? dist : 256 + (dist >> 7); }
} g_Tables;


class CBitWriter
{
  CBytes &_out;
  UInt64 _acc;
  unsigned _num;
public:
  CBitWriter(CBytes &out): _out(out), _acc(0), _num(0) {}
  void Write(UInt32 value, unsigned numBits)
  {
    _acc |= (UInt64)value << _num;
    _num += numBits;
    for (; _num >= 8; _num -= 8, _acc >>= 8)
      _out.push_back((Byte)_acc);
  }
  void Align() { if (_num) Write(0, 8 - _num); }
};


struct CHuffman
{
  std::vector<UInt32> Freqs, Codes;
  std::vector<Byte> Lens;

  CHuffman(unsigned num): Freqs(num), Codes(num), Lens(num) {}
  void Build(unsigned maxLen)
  {
    // Some decoders don't support the table with one code
    unsigned num = 0;
    for (const UInt32 f : Freqs)
      num += (f != 0);
    for (size_t i = 0; num < 2; i++)
      if (Freqs[i] == 0)
      {
        Freqs[i] = 1;
        num++;
      }
    Huffman_Generate(Freqs.data(), Codes.data(), Lens.data(), (unsigned)Freqs.size(), maxLen);
    for (size_t i = 0; i < Codes.size(); i++)
    {
      UInt32 r = 0;
      for (unsigned k = 0; k < Lens[i]; k++)
        r |= ((Codes[i] >> k) & 1) << (Lens[i] - 1 - k);
      Codes[i] = r;
    }
  }
  void Write(CBitWriter &bw, unsigned symbol) const { bw.Write(Codes[symbol], Lens[symbol]); }
  UInt64 GetBits() const
  {
    UInt64 n = 0;
    for (size_t i = 0; i < Lens.size(); i++)
      n += (UInt64)Freqs[i] * Lens[i];
    return n;
  }
};


static void EncodeChunk(const Byte *data, UInt32 size, const UInt32 *matches, CBytes &out)
{
  out.clear();
  std::vector<UInt32> symbols; // literal or (len << 16) | distance
  symbols.reserve(size);
  CHuffman lit(kNumLitLen), dist(kNumDist);
  UInt64 extraBits = 0;
  const auto addLiteral = [&](UInt32 pos)
  {
    symbols.push_back(data[pos]);
    lit.Freqs[data[pos]]++;
  };
  for (UInt32 pos = 0; pos < size;)
  {
    UInt32 m = matches[pos];
    if (m == 0)
    {
      addLiteral(pos++);
      continue;
    }
    // lazy parsing: the match from next position can be better
    while (pos + 1 < size && (matches[pos + 1] >> 16) > (m >> 16))
    {
      addLiteral(pos++);
      m = matches[pos];
    }
    symbols.push_back(m);
    const unsigned lenSlot = g_Tables.LenSlot[m >> 16];
    const unsigned distSlot = g_Tables.DistSlot[CTables::DistIndex(m & 0xFFFF)];
    lit.Freqs[257 + lenSlot]++;
    dist.Freqs[distSlot]++;
    extraBits += (UInt32)g_Tables.LenExtra[lenSlot] + g_Tables.DistExtra[distSlot];
    pos += m >> 16;
  }
  lit.Freqs[256] = 1;
  lit.Build(15);
  dist.Build(15);

  unsigned numLit = kNumLitLen, numDist = kNumDist;
  while (numLit > 257 && lit.Lens[numLit - 1] == 0) numLit--;
  while (numDist > 1 && dist.Lens[numDist - 1] == 0) numDist--;
  CBytes lens(lit.Lens.begin(), lit.Lens.begin() + numLit);
  lens.insert(lens.end(), dist.Lens.begin(), dist.Lens.begin() + numDist);

  struct CLevel { Byte Symbol, Extra, ExtraBits; };
  std::vector<CLevel> levels;
  CHuffman lev(kNumLevels);
  const auto addLevel = [&](unsigned symbol, size_t extra, unsigned bits)
  {
    levels.push_back({ (Byte)symbol, (Byte)extra, (Byte)bits });
    lev.Freqs[symbol]++;
    extraBits += bits;
  };
  for (size_t i = 0; i < lens.size();)
  {
    const Byte v = lens[i];
    size_t n = 1;
    while (i + n < lens.size() && lens[i + n] == v)
      n++;
    i += n;
    if (v != 0)
    {
      addLevel(v, 0, 0);
      n--;
    }
    while (n >= 3)
    {
      const size_t cur = std::min(n, (size_t)(v != 0 ? 6 : 138));
      if (v != 0)
        addLevel(16, cur - 3, 2);
      else if (cur < 11)
        addLevel(17, cur - 3, 3);
      else
        addLevel(18, cur - 11, 7);
      n -= cur;
    }
    while (n--)
      addLevel(v, 0, 0);
  }
  lev.Build(7);
  static const Byte kOrder[kNumLevels] = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
  unsigned numLevels = kNumLevels;
  while (numLevels > 4 && lev.Lens[kOrder[numLevels - 1]] == 0) numLevels--;

  const UInt64 bits = 3 + 14 + 3 * numLevels + lev.GetBits() + lit.GetBits() + dist.GetBits() + extraBits;
  CBitWriter bw(out);
  if (bits / 8 + 6 >= size)
  {
    // stored blocks
    out.reserve(size + 10);
    while (size)
    {
      const UInt32 cur = std::min(size, (UInt32)0xFFFF);
      bw.Write(0, 8);
      bw.Write(cur, 16);
      bw.Write(cur ^ 0xFFFF, 16);
      out.insert(out.end(), data, data + cur);
      data += cur;
      size -= cur;
    }
    return;
  }

  out.reserve((size_t)(bits / 8 + 16));
  bw.Write(0 | (2 << 1), 3); // dynamic Huffman codes
  bw.Write(numLit - 257, 5);
  bw.Write(numDist - 1, 5);
  bw.Write(numLevels - 4, 4);
  for (unsigned i = 0; i < numLevels; i++)
    bw.Write(lev.Lens[kOrder[i]], 3);
  for (const CLevel &l : levels)
  {
    lev.Write(bw, l.Symbol);
    bw.Write(l.Extra, l.ExtraBits);
  }
  for (const UInt32 s : symbols)
  {
    if (s < 256)
    {
      lit.Write(bw, s);
      continue;
    }
    const unsigned len = s >> 16, d = s & 0xFFFF;
    const unsigned lenSlot = g_Tables.LenSlot[len];
    lit.Write(bw, 257 + lenSlot);
    bw.Write(len - g_Tables.LenBase[lenSlot], g_Tables.LenExtra[lenSlot]);
    const unsigned distSlot = g_Tables.DistSlot[CTables::DistIndex(d)];
    dist.Write(bw, distSlot);
    bw.Write(d - g_Tables.DistBase[distSlot], g_Tables.DistExtra[distSlot]);
  }
  lit.Write(bw, 256);
  // empty stored block aligns the stream to the byte
  bw.Write(0, 3);
  bw.Align();
  bw.Write(0, 16);
  bw.Write(0xFFFF, 16);
}


CEncoder::CEncoder(unsigned level):
    _finder(GetFinder()),
    _depth(level < 5 ? 4 : level < 7 ? 16 : level < 9 ? 48 : 128),
    _niceLen(level < 7 ? 64 : 258)
  {}


struct CBatch
{
  CBytes Data;
  UInt32 Size;
  CMatches Matches;
  std::future<bool> Gpu;

  CBatch(): Data(kBatchSize + kPadding), Size(0), Matches(kBatchSize) {}
};

Z7_COM7F_IMF(CEncoder::Code(ISequentialInStream *inStream, ISequentialOutStream *outStream,
    const UInt64 * /* inSize */, const UInt64 * /* outSize */, ICompressProgressInfo *progress))
{
  COM_TRY_BEGIN
  CBatch batches[2]; // GPU works with one batch, while CPU threads work with another batch
  std::vector<CBytes> outs(kBatchSize / kChunkSize);
  UInt64 inProcessed = 0, outProcessed = 0;

  const auto start = [&](CBatch &b) -> HRESULT
  {
    size_t size = kBatchSize;
    RINOK(ReadStream(inStream, b.Data.data(), &size))
    b.Size = (UInt32)size;
    memset(b.Data.data() + size, 0, kPadding);
    if (size != 0 && _finder)
      b.Gpu = std::async(std::launch::async, [this, &b]()
          { return _finder->Run(b.Data, b.Size, _depth, _niceLen, b.Matches); });
    return S_OK;
  };

  RINOK(start(batches[0]))
  for (unsigned i = 0; batches[i].Size != 0; i ^= 1)
  {
    CBatch &b = batches[i];
    const bool useGpu = b.Gpu.valid() && b.Gpu.get();
    RINOK(start(batches[i ^ 1]))
    const UInt32 numChunks = (b.Size + kChunkSize - 1) / kChunkSize;
    NWindows::ParallelFor(numChunks, [&](size_t k)
    {
      const size_t pos = k * kChunkSize;
      const UInt32 size = std::min(kChunkSize, b.Size - (UInt32)pos);
      if (!useGpu)
        FindMatches_Cpu(&b.Data[pos], size, _depth, _niceLen, &b.Matches[pos]);
      EncodeChunk(&b.Data[pos], size, &b.Matches[pos], outs[k]);
    });
    for (UInt32 k = 0; k < numChunks; k++)
    {
      RINOK(WriteStream(outStream, outs[k].data(), outs[k].size()))
      outProcessed += outs[k].size();
    }
    inProcessed += b.Size;
    if (progress)
      RINOK(progress->SetRatioInfo(&inProcessed, &outProcessed))
  }
  static const Byte kFinalBlock[2] = { 3, 0 };
  return WriteStream(outStream, kFinalBlock, 2);
  COM_TRY_END
}

}}}
