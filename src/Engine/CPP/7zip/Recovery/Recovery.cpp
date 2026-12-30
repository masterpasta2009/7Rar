/* Recovery.cpp

Recovery record
---------------
The record is placed in the space between compressed data and the header of archive:
  7z  : before the header that is pointed by the signature header,
  zip : before the central directory.
The offsets in the archive are corrected, so any program still can read that archive.

  CRecordHeader, CRC32 of all blocks, CRecordEnd
  parity blocks
  the copy of first part

All bytes of archive, except of the record, are "data". Data is divided to blocks. Block (i) belongs to
group (i % NumGroups). So the damage of any continuous range is distributed over all groups.
Blocks with wrong CRC32 are erased blocks for Reed-Solomon code.

shortcut: only overwritten or cut off data can be restored. If bytes were inserted or removed
in the middle of archive, all next blocks are lost. It requires search for shifted blocks.

Recovery volumes
----------------
name.7z.rev01, name.7z.rev02, ... Any N recovery volumes replace any N lost volumes (name.7z.001, ...).
  CVolumeHeader, (size, SHA-256) of each volume, CRC32
  parity data
*/

#include "../../Common/Common.h"

#include <string.h>

#include <algorithm>
#include <memory>
#include <vector>

#include "../../../C/7zCrc.h"
#include "../../../C/Sha256.h"

#include "../../Common/IntToString.h"
#include "../../Common/StringToInt.h"

#include "../../Windows/ErrorMsg.h"
#include "../../Windows/FileDir.h"
#include "../../Windows/FileFind.h"
#include "../../Windows/FileIO.h"
#include "../../Windows/ParallelFor.h"

#include "Recovery.h"
#include "ReedSolomon.h"

#undef min
#undef max

using namespace NWindows;
using namespace NFile;

namespace NRecovery {

const char * const kHelp =
    "  rr [-n{Percent}] : add Recovery Record to 7z and zip archives (default: 5%)\n"
    "  rr- : remove recovery record\n"
    "  ri : show Information about recovery record\n"
    "  rv [-n{Number}] : create Recovery Volumes for name.001, name.002, ... (default: 1)\n"
    "  rc : reconstruct damaged archive or missing volumes\n";

static const char * const kCommands[] = { "rr", "rr-", "ri", "rv", "rc" };

static CFSTR const kTempExt = FTEXT(".7rar-tmp");

static const Byte kRecordMagic[16] = { '7','R','a','r','R','e','c','o','v','e','r','y', 0x1A, 0xF1, 0x8E, 0 };
static const Byte kVolumeMagic[16] = { '7','R','a','r','R','e','c','V','o','l','u','m', 0x1A, 0xF1, 0x8F, 0 };
static const UInt32 kVersion = 1;

static const UInt32 kBlockSize_Min = 1 << 9;
static const UInt32 kBlockSize_Max = 1 << 20;
static const unsigned kGroupData_Max = 200; // larger group is better for scattered damage, but it is slower

typedef std::vector<Byte> CBytes;

struct CRecordHeader
{
  Byte Magic[16];
  UInt32 Version;
  UInt32 Percent;
  UInt64 GapPos;
  UInt64 GapSize;
  UInt64 DataSize;
  UInt32 BlockSize;
  UInt32 NumBlocks;
  UInt32 NumGroups;
  UInt32 NumParity; // in each group
  Byte Sha[SHA256_DIGEST_SIZE]; // of all data
};

struct CRecordEnd
{
  UInt32 TableSize; // the size of all parts: header, CRCs and CRecordEnd
  UInt32 Crc;
};

struct CVolumeHeader
{
  Byte Magic[16];
  UInt32 Version;
  UInt32 NumData;
  UInt32 NumParity;
  UInt32 Index;
  UInt64 Size; // the size of parity data
  Byte Sha[SHA256_DIGEST_SIZE]; // of parity data
};

struct CVolumeItem
{
  UInt64 Size;
  Byte Sha[SHA256_DIGEST_SIZE];
};


static void Error(const char *message, const FString &path)
{
  UString s (message);
  s += " : ";
  s += fs2us(path);
  throw s;
}

static void SystemError(const FString &path)
{
  const DWORD code = ::GetLastError();
  UString s = NError::MyFormatMessage(code == 0 ? (DWORD)ERROR_WRITE_FAULT : code);
  s += " : ";
  s += fs2us(path);
  throw s;
}


class CProgress
{
  CStdOutStream &_so;
  UInt64 _total;
  UInt64 _done;
  unsigned _percent;
public:
  CProgress(CStdOutStream &so): _so(so), _total(1), _done(0), _percent((unsigned)-1) {}
  void Init(UInt64 total) { _total = total ? total : 1; _done = 0; }
  void Add(UInt64 size)
  {
    _done += size;
    const unsigned p = (unsigned)(_done >= _total ? 100 : _done * 100 / _total);
    if (p == _percent)
      return;
    _percent = p;
    char s[16];
    _so << "\r" << (p < 10 ? "  " : p < 100 ? " " : "");
    ConvertUInt32ToString(p, s);
    _so << s << "%";
    _so.Flush();
  }
  void Finish() { if (_percent != (unsigned)-1) _so << "\r     \r"; }
};


struct CFile
{
  NIO::CInFile In;
  NIO::COutFile Out;
  FString Path;
  UInt64 Size;

  void Open(const FString &path)
  {
    Path = path;
    if (!In.Open(path) || !In.GetLength(Size))
      SystemError(path);
  }

  // The bytes after the end of file and unreadable bytes are zeros, if (repair)
  void Read(UInt64 pos, Byte *data, size_t size, bool repair = false)
  {
    UInt64 t;
    size_t processed = 0;
    if ((!In.Seek(pos, t) || !In.ReadFull(data, size, processed)) && !repair)
      SystemError(Path);
    if (processed != size)
    {
      if (!repair)
        Error("Unexpected end of file", Path);
      memset(data + processed, 0, size - processed);
    }
  }
};


// Output file. It's deleted in destructor, if there was no call of Rename()
class CTempOut
{
  bool _created;
public:
  NIO::COutFile File;
  FString Path;

  CTempOut(): _created(false) {}
  ~CTempOut()
  {
    File.Close();
    if (_created)
      NDir::DeleteFileAlways(Path);
  }
  void Create(const FString &path)
  {
    Path = path;
    if (!File.Open(path, FILE_SHARE_READ, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL))
      SystemError(path);
    _created = true;
  }
  void Write(const void *data, size_t size)
  {
    while (size)
    {
      const UInt32 cur = (UInt32)std::min(size, (size_t)1 << 22);
      UInt32 processed;
      if (!File.Write(data, cur, processed) || processed == 0)
        SystemError(Path);
      data = (const Byte *)data + processed;
      size -= processed;
    }
  }
  void Write(UInt64 pos, const void *data, size_t size)
  {
    UInt64 t;
    if (!File.Seek(pos, t))
      SystemError(Path);
    Write(data, size);
  }
  void Close()
  {
    if (!::FlushFileBuffers(File.GetHandle()) || !File.Close())
      SystemError(Path);
  }
  void Rename(const FString &path)
  {
    // ReplaceFile keeps creation time, security attributes and alternate streams of old file
    if (!::ReplaceFileW(path, Path, NULL, REPLACEFILE_IGNORE_MERGE_ERRORS, NULL, NULL))
      if (!::MoveFileExW(Path, path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        SystemError(path);
    _created = false;
  }
};


static UInt32 GetU32(const Byte *p) { UInt32 v; memcpy(&v, p, 4); return v; }
static UInt64 GetU64(const Byte *p) { UInt64 v; memcpy(&v, p, 8); return v; }
static void SetU32(Byte *p, UInt32 v) { memcpy(p, &v, 4); }
static void SetU64(Byte *p, UInt64 v) { memcpy(p, &v, 8); }


// The change of bytes in archive that corrects the offsets
struct CPatch
{
  UInt64 Pos;
  CBytes Data;
};

struct CLayout
{
  UInt64 HeaderPos; // the recovery record is placed before that position
  std::vector<CPatch> Patches;
};

static const Byte k7zSignature[6] = { '7', 'z', 0xBC, 0xAF, 0x27, 0x1C };

// It returns false for unsupported format. (delta) is the change of the size of recovery record.
static bool GetLayout(CFile &file, Int64 delta, CLayout &layout)
{
  layout.Patches.clear();
  if (file.Size < 22)
    return false;
  Byte h[32];
  file.Read(0, h, 22);
  if (memcmp(h, k7zSignature, 6) == 0)
  {
    if (file.Size < 32)
      return false;
    file.Read(0, h, 32);
    const UInt64 offset = GetU64(h + 12);
    const UInt64 size = GetU64(h + 20);
    if (GetU32(h + 8) != CrcCalc(h + 12, 20)
        || size == 0
        || offset > file.Size - 32
        || size > file.Size - 32 - offset)
      return false;
    layout.HeaderPos = 32 + offset;
    SetU64(h + 12, offset + (UInt64)delta);
    SetU32(h + 8, CrcCalc(h + 12, 20));
    layout.Patches.push_back({ 0, CBytes(h, h + 32) });
    return true;
  }

  if (h[0] != 'P' || h[1] != 'K')
    return false;
  const size_t tailSize = (size_t)std::min(file.Size, (UInt64)(22 + 0xFFFF));
  const UInt64 tailPos = file.Size - tailSize;
  CBytes tail(tailSize);
  file.Read(tailPos, tail.data(), tailSize);
  for (size_t i = tailSize - 22 + 1; i != 0;)
  {
    i--;
    Byte *e = tail.data() + i;
    if (GetU32(e) != 0x06054B50 || (size_t)22 + (e[20] | ((size_t)e[21] << 8)) != tailSize - i)
      continue;
    const UInt64 ecdPos = tailPos + i;
    UInt64 cdSize = GetU32(e + 12);
    UInt64 cdPos = GetU32(e + 16);
    UInt64 cdEnd = ecdPos;
    if (ecdPos >= 20 + 56)
    {
      Byte loc[20];
      file.Read(ecdPos - 20, loc, 20);
      if (GetU32(loc) == 0x07064B50)
      {
        cdEnd = GetU64(loc + 8);
        if (cdEnd > ecdPos - 20 - 56)
          return false;
        CBytes e64(56);
        file.Read(cdEnd, e64.data(), 56);
        if (GetU32(e64.data()) != 0x06064B50)
          return false;
        cdSize = GetU64(e64.data() + 40);
        cdPos = GetU64(e64.data() + 48);
        SetU64(e64.data() + 48, cdPos + (UInt64)delta);
        layout.Patches.push_back({ cdEnd, e64 });
        SetU64(loc + 8, cdEnd + (UInt64)delta);
        layout.Patches.push_back({ ecdPos - 20, CBytes(loc, loc + 20) });
      }
    }
    // SFX stubs and another unusual files are not supported
    if (cdPos > cdEnd || cdEnd - cdPos != cdSize || cdSize < 46)
      return false;
    Byte sig[4];
    file.Read(cdPos, sig, 4);
    if (GetU32(sig) != 0x02014B50)
      return false;
    if (GetU32(e + 16) != 0xFFFFFFFF)
    {
      const UInt64 newPos = cdPos + (UInt64)delta;
      if (newPos >= 0xFFFFFFFF)
        Error("The zip archive without Zip64 headers would be larger than 4 GB", file.Path);
      SetU32(e + 16, (UInt32)newPos);
      layout.Patches.push_back({ ecdPos, CBytes(e, e + 22) });
    }
    layout.HeaderPos = cdPos;
    return true;
  }
  return false;
}


struct CRecord
{
  CRecordHeader H;
  std::vector<UInt32> Crcs; // data blocks, then parity blocks

  size_t NumAllParity() const { return (size_t)H.NumGroups * H.NumParity; }
  size_t TableSize() const { return sizeof(H) + 4 * (H.NumBlocks + NumAllParity()) + sizeof(CRecordEnd); }
  UInt64 ParityPos() const { return H.GapPos + TableSize(); }
  unsigned GroupSize(size_t group) const
    { return (unsigned)((H.NumBlocks - group + H.NumGroups - 1) / H.NumGroups); }

  void Init(UInt64 dataSize, UInt64 gapPos, UInt32 percent)
  {
    memset(&H, 0, sizeof(H));
    memcpy(H.Magic, kRecordMagic, sizeof(H.Magic));
    H.Version = kVersion;
    H.Percent = percent;
    H.GapPos = gapPos;
    H.DataSize = dataSize;
    const UInt64 size = (dataSize / 10000 + kBlockSize_Min) / kBlockSize_Min * kBlockSize_Min;
    H.BlockSize = (UInt32)std::min(size, (UInt64)kBlockSize_Max);
    const UInt64 numBlocks = (dataSize + H.BlockSize - 1) / H.BlockSize;
    if (numBlocks > ((UInt32)1 << 26))
      throw UString("The archive is too big for recovery record");
    H.NumBlocks = (UInt32)numBlocks;
    const UInt32 k = std::min(kGroupData_Max, (UInt32)(kMaxBlocks - 1) * 100 / (100 + percent));
    H.NumGroups = (H.NumBlocks + k - 1) / k;
    H.NumParity = (GroupSize(0) * percent + 99) / 100;
    H.GapSize = 2 * (UInt64)TableSize() + (UInt64)NumAllParity() * H.BlockSize;
    Crcs.assign(H.NumBlocks + NumAllParity(), 0);
  }

  CBytes GetTable() const
  {
    CBytes b(TableSize());
    memcpy(b.data(), &H, sizeof(H));
    memcpy(b.data() + sizeof(H), Crcs.data(), Crcs.size() * 4);
    CRecordEnd e;
    e.TableSize = (UInt32)b.size();
    memcpy(b.data() + b.size() - sizeof(e), &e, 4);
    e.Crc = CrcCalc(b.data(), b.size() - 4);
    memcpy(b.data() + b.size() - 4, &e.Crc, 4);
    return b;
  }

  // It checks also that the table is not a part of another archive that is stored in this archive
  bool Parse(CFile &file, UInt64 pos)
  {
    if (pos > file.Size || file.Size - pos < sizeof(H))
      return false;
    file.Read(pos, (Byte *)&H, sizeof(H), true);
    if (memcmp(H.Magic, kRecordMagic, sizeof(H.Magic)) != 0
        || H.Version != kVersion
        || H.BlockSize < kBlockSize_Min || H.BlockSize > kBlockSize_Max
        || H.DataSize == 0
        || H.DataSize > ((UInt64)1 << 46)
        || H.NumBlocks != (H.DataSize + H.BlockSize - 1) / H.BlockSize
        || H.NumGroups == 0 || H.NumGroups > H.NumBlocks
        || H.NumParity == 0
        || H.GapPos > H.DataSize
        || (UInt64)GroupSize(0) + H.NumParity > kMaxBlocks)
      return false;
    const size_t size = TableSize();
    if (size > file.Size - pos
        || H.GapSize != 2 * (UInt64)size + (UInt64)NumAllParity() * H.BlockSize
        || (pos != H.GapPos && pos != H.GapPos + H.GapSize - size)
        || H.DataSize / 4 > file.Size) // it's impossible to restore so many data
      return false;
    CBytes b(size);
    file.Read(pos, b.data(), size, true);
    if (GetU32(b.data() + size - 4) != CrcCalc(b.data(), size - 4))
      return false;
    Crcs.resize(H.NumBlocks + NumAllParity());
    memcpy(Crcs.data(), b.data() + sizeof(H), Crcs.size() * 4);
    return true;
  }

  // for archive that is not damaged
  bool Find_Before(CFile &file, UInt64 headerPos)
  {
    CRecordEnd e;
    if (headerPos < sizeof(e))
      return false;
    file.Read(headerPos - sizeof(e), (Byte *)&e, sizeof(e), true);
    return e.TableSize < headerPos
        && Parse(file, headerPos - e.TableSize)
        && H.GapPos + H.GapSize == headerPos;
  }

  bool Find_Anywhere(CFile &file, CProgress &progress)
  {
    const size_t kStep = 1 << 22;
    const size_t kOverlap = sizeof(kRecordMagic) - 1;
    CBytes b(kStep + kOverlap);
    for (UInt64 pos = 0; pos < file.Size; pos += kStep)
    {
      const size_t cur = (size_t)std::min(file.Size - pos, (UInt64)b.size());
      file.Read(pos, b.data(), cur, true);
      const Byte *p = b.data(), *end = p + cur;
      while ((p = std::search(p, end, kRecordMagic, kRecordMagic + sizeof(kRecordMagic))) != end)
      {
        if (Parse(file, pos + (size_t)(p - b.data())))
          return true;
        p++;
      }
      progress.Add(std::min(cur, kStep));
    }
    return false;
  }

  void ReadData(CFile &file, UInt64 pos, Byte *data, size_t size, bool repair) const
  {
    if (pos < H.GapPos)
    {
      const size_t cur = (size_t)std::min((UInt64)size, H.GapPos - pos);
      file.Read(pos, data, cur, repair);
      pos += cur;
      data += cur;
      size -= cur;
    }
    if (size)
      file.Read(pos + H.GapSize, data, size, repair);
  }

  void WriteData(CTempOut &out, UInt64 pos, const Byte *data, size_t size) const
  {
    if (pos < H.GapPos)
    {
      const size_t cur = (size_t)std::min((UInt64)size, H.GapPos - pos);
      out.Write(pos, data, cur);
      pos += cur;
      data += cur;
      size -= cur;
    }
    if (size)
      out.Write(pos + H.GapSize, data, size);
  }

  size_t DataBlockSize(size_t block) const
    { return (size_t)std::min((UInt64)H.BlockSize, H.DataSize - (UInt64)block * H.BlockSize); }

  void ReadBlock(CFile &file, size_t block, Byte *data, bool repair) const
  {
    const size_t cur = DataBlockSize(block);
    memset(data + cur, 0, H.BlockSize - cur);
    ReadData(file, (UInt64)block * H.BlockSize, data, cur, repair);
  }

  // It calculates parity blocks for the data from (file), and writes the record to (out)
  // shortcut: each group is read with seeks over the whole file, it's slow for HDD. Another way: large buffer for some groups
  void Create(CFile &file, CTempOut &out, CProgress &progress)
  {
    const unsigned k = GroupSize(0);
    CBytes buf((size_t)(k + H.NumParity) * H.BlockSize);
    for (size_t g = 0; g < H.NumGroups; g++)
    {
      std::vector<const Byte *> data;
      std::vector<Byte *> parity;
      for (unsigned i = 0; i < GroupSize(g); i++)
      {
        Byte *p = &buf[(size_t)i * H.BlockSize];
        const size_t block = i * (size_t)H.NumGroups + g;
        ReadBlock(file, block, p, false);
        Crcs[block] = CrcCalc(p, H.BlockSize);
        data.push_back(p);
      }
      for (unsigned j = 0; j < H.NumParity; j++)
        parity.push_back(&buf[(size_t)(k + j) * H.BlockSize]);
      Encode(data, parity, H.BlockSize);
      for (unsigned j = 0; j < H.NumParity; j++)
      {
        const size_t index = j * (size_t)H.NumGroups + g;
        Crcs[H.NumBlocks + index] = CrcCalc(parity[j], H.BlockSize);
        out.Write(ParityPos() + (UInt64)index * H.BlockSize, parity[j], H.BlockSize);
      }
      progress.Add((UInt64)data.size() * H.BlockSize);
    }
    const CBytes table = GetTable();
    out.Write(H.GapPos, table.data(), table.size());
    out.Write(H.GapPos + H.GapSize - table.size(), table.data(), table.size());
  }

  void CalcSha(CFile &file, Byte *digest, CProgress &progress) const
  {
    CSha256 sha;
    Sha256_Init(&sha);
    CBytes buf(1 << 22);
    for (UInt64 pos = 0; pos < H.DataSize;)
    {
      const size_t cur = (size_t)std::min(H.DataSize - pos, (UInt64)buf.size());
      ReadData(file, pos, buf.data(), cur, false);
      Sha256_Update(&sha, buf.data(), cur);
      pos += cur;
      progress.Add(cur);
    }
    Sha256_Final(&sha, digest);
  }
};


static const char * const kUnsupported =
    "Recovery record can be added only to undamaged 7z and zip archives. Use recovery volumes for another formats";

// (percent == 0) removes the record
static void ChangeRecord(const FString &path, UInt32 percent, CStdOutStream &so)
{
  CProgress progress(so);
  CFile file;
  file.Open(path);
  CLayout layout;
  if (!GetLayout(file, 0, layout))
    Error(kUnsupported, path);

  CRecord old;
  const UInt64 oldSize = old.Find_Before(file, layout.HeaderPos) ? old.H.GapSize : 0;
  if (oldSize == 0 && percent == 0)
  {
    so << "There is no recovery record : " << fs2us(path) << endl;
    return;
  }
  const UInt64 gapPos = layout.HeaderPos - oldSize;
  const UInt64 dataSize = file.Size - oldSize;
  CRecord rec;
  UInt64 newSize = 0;
  if (percent)
  {
    rec.Init(dataSize, gapPos, percent);
    newSize = rec.H.GapSize;
  }
  GetLayout(file, (Int64)(newSize - oldSize), layout);

  CTempOut out;
  out.Create(path + kTempExt);
  progress.Init(dataSize * (percent ? 3 : 1));
  CBytes buf(1 << 22);
  for (UInt64 pos = 0; pos < file.Size;)
  {
    if (pos == gapPos)
      pos += oldSize;
    const UInt64 end = pos < gapPos ? gapPos : file.Size;
    const size_t cur = (size_t)std::min(end - pos, (UInt64)buf.size());
    file.Read(pos, buf.data(), cur);
    out.Write(pos < gapPos ? pos : pos - oldSize + newSize, buf.data(), cur);
    pos += cur;
    progress.Add(cur);
  }
  for (const CPatch &p : layout.Patches)
    out.Write(p.Pos < gapPos ? p.Pos : p.Pos - oldSize + newSize, p.Data.data(), p.Data.size());

  if (percent)
  {
    CFile written;
    // COutFile was opened with FILE_SHARE_READ, so we need shared access for writing here
    written.Path = out.Path;
    if (!written.In.OpenShared(out.Path, true) || !written.In.GetLength(written.Size))
      SystemError(out.Path);
    rec.CalcSha(written, rec.H.Sha, progress);
    rec.Create(written, out, progress);
  }
  out.Close();
  file.In.Close();
  out.Rename(path);
  progress.Finish();
  so << (percent ? "Recovery record was added : " : "Recovery record was removed : ") << fs2us(path) << endl;
}


static bool ShowInfo(const FString &path, CStdOutStream &so)
{
  CFile file;
  file.Open(path);
  CLayout layout;
  CRecord rec;
  if (!GetLayout(file, 0, layout) || !rec.Find_Before(file, layout.HeaderPos))
  {
    so << "There is no recovery record : " << fs2us(path) << endl;
    return false;
  }
  so << "Recovery record = " << rec.H.Percent << "%" << endl
     << "Size = " << rec.H.GapSize << endl;
  return true;
}


static FString GetFixedPath(const FString &path)
{
  const int slash = path.ReverseFind_PathSepar();
  FString name = path.Ptr((unsigned)(slash + 1));
  FString prefix = path.Left((unsigned)(slash + 1));
  FString ext;
  const int dot = name.ReverseFind_Dot();
  if (dot > 0)
  {
    ext = name.Ptr((unsigned)dot);
    name.DeleteFrom((unsigned)dot);
  }
  for (unsigned i = 1;; i++)
  {
    FString s = prefix + name + FTEXT(".fixed");
    if (i > 1)
      s.Add_UInt32(i);
    s += ext;
    if (!NFind::DoesFileOrDirExist(s))
      return s;
  }
}


static int RepairRecord(const FString &path, CStdOutStream &so)
{
  CProgress progress(so);
  CFile file;
  file.Open(path);
  CRecord rec;
  {
    CLayout layout;
    if (!GetLayout(file, 0, layout) || !rec.Find_Before(file, layout.HeaderPos))
    {
      progress.Init(file.Size);
      if (!rec.Find_Anywhere(file, progress))
      {
        progress.Finish();
        so << "There is no recovery record : " << fs2us(path) << endl;
        return 2;
      }
    }
  }
  const CRecordHeader &H = rec.H;
  const UInt32 blockSize = H.BlockSize;
  progress.Init(H.DataSize * 4 + H.GapSize);

  CTempOut out;
  const FString fixedPath = GetFixedPath(path);
  out.Create(fixedPath + kTempExt);

  const unsigned k = rec.GroupSize(0);
  CBytes buf(std::max((size_t)(k + H.NumParity) * blockSize, (size_t)1 << 22));
  // sequential copying is fast. Then we write only restored blocks
  for (UInt64 pos = 0; pos < H.DataSize + H.GapSize;)
  {
    const size_t cur = (size_t)std::min(H.DataSize + H.GapSize - pos, (UInt64)1 << 22);
    file.Read(pos, buf.data(), cur, true);
    out.Write(buf.data(), cur);
    pos += cur;
    progress.Add(cur);
  }
  size_t numDamaged = 0, numLostGroups = 0;
  for (size_t g = 0; g < H.NumGroups; g++)
  {
    std::vector<Byte *> data;
    std::vector<unsigned> lost;
    for (unsigned i = 0; i < rec.GroupSize(g); i++)
    {
      Byte *p = &buf[(size_t)i * blockSize];
      const size_t block = i * (size_t)H.NumGroups + g;
      rec.ReadBlock(file, block, p, true);
      if (CrcCalc(p, blockSize) != rec.Crcs[block])
        lost.push_back(i);
      data.push_back(p);
    }
    if (!lost.empty())
    {
      numDamaged += lost.size();
      std::vector<unsigned> parityIdx;
      std::vector<Byte *> parity;
      for (unsigned j = 0; j < H.NumParity && parity.size() < lost.size(); j++)
      {
        Byte *p = &buf[(size_t)(k + j) * blockSize];
        const size_t index = j * (size_t)H.NumGroups + g;
        file.Read(rec.ParityPos() + (UInt64)index * blockSize, p, blockSize, true);
        if (CrcCalc(p, blockSize) != rec.Crcs[H.NumBlocks + index])
          continue;
        parityIdx.push_back(j);
        parity.push_back(p);
      }
      if (!Decode(data, lost, parityIdx, parity, blockSize))
        numLostGroups++;
    }
    for (const unsigned i : lost)
    {
      const size_t block = i * (size_t)H.NumGroups + g;
      rec.WriteData(out, (UInt64)block * blockSize, data[i], rec.DataBlockSize(block));
    }
    progress.Add((UInt64)data.size() * blockSize);
  }

  if (numLostGroups)
  {
    progress.Finish();
    so << "Too many damaged blocks: " << (UInt64)numDamaged << " of " << H.NumBlocks
       << ". Recovery record can't restore this archive : " << fs2us(path) << endl;
    return 2;
  }

  CFile written;
  written.Path = out.Path;
  if (!written.In.OpenShared(out.Path, true) || !written.In.GetLength(written.Size))
    SystemError(out.Path);
  Byte digest[SHA256_DIGEST_SIZE];
  rec.CalcSha(written, digest, progress);
  if (memcmp(digest, H.Sha, sizeof(digest)) != 0)
    Error("Checksum error in restored data", path);
  rec.Create(written, out, progress); // the record also can be damaged
  written.In.Close();
  if (numDamaged == 0)
  {
    // the record itself or its place could be damaged
    bool same = (file.Size == H.DataSize + H.GapSize);
    CRecord first;
    same = same && first.Parse(file, H.GapPos) && first.Parse(file, H.GapPos + H.GapSize - rec.TableSize());
    for (size_t i = 0; same && i < rec.NumAllParity(); i++)
    {
      file.Read(rec.ParityPos() + (UInt64)i * blockSize, buf.data(), blockSize, true);
      same = (CrcCalc(buf.data(), blockSize) == rec.Crcs[H.NumBlocks + i]);
    }
    if (same)
    {
      progress.Finish();
      so << "The archive is not damaged : " << fs2us(path) << endl;
      return 0;
    }
  }
  out.Close();
  out.Rename(fixedPath);
  progress.Finish();
  so << "Restored blocks: " << (UInt64)numDamaged << endl
     << "Repaired archive = " << fs2us(fixedPath) << endl;
  return 0;
}


static FString GetVolPath(const FString &base, unsigned index)
{
  char s[16];
  ConvertUInt32ToString(index + 1, s);
  FString path = base;
  path.Add_Dot();
  for (size_t len = strlen(s); len < 3; len++)
    path.Add_Char('0');
  path += s;
  return path;
}

static FString GetRevPath(const FString &base, unsigned index)
{
  FString path = base;
  path += ".rev";
  if (index < 9)
    path.Add_Char('0');
  path.Add_UInt32(index + 1);
  return path;
}

// name.7z.001, name.7z.rev01 -> name.7z
static bool GetVolBase(const FString &path, FString &base)
{
  const int dot = path.ReverseFind_Dot();
  if (dot <= 0 || dot < path.ReverseFind_PathSepar())
    return false;
  const FChar *ext = path.Ptr((unsigned)dot + 1);
  if (FString(ext).IsPrefixedBy_Ascii_NoCase("rev"))
    ext += 3;
  else if (wcslen(ext) < 3)
    return false;
  const FChar *end;
  ConvertStringToUInt32(ext, &end);
  if (*ext == 0 || *end != 0)
    return false;
  base = path.Left((unsigned)dot);
  return true;
}


static const size_t kVolStep = 1 << 18;

struct CVolumeTable
{
  CVolumeHeader H;
  std::vector<CVolumeItem> Items;

  size_t GetSize() const { return sizeof(H) + Items.size() * sizeof(CVolumeItem) + 4; }

  CBytes Get() const
  {
    CBytes b(GetSize());
    memcpy(b.data(), &H, sizeof(H));
    memcpy(b.data() + sizeof(H), Items.data(), Items.size() * sizeof(CVolumeItem));
    SetU32(b.data() + b.size() - 4, CrcCalc(b.data(), b.size() - 4));
    return b;
  }

  bool Parse(CFile &file)
  {
    if (file.Size < sizeof(H))
      return false;
    file.Read(0, (Byte *)&H, sizeof(H), true);
    if (memcmp(H.Magic, kVolumeMagic, sizeof(H.Magic)) != 0
        || H.Version != kVersion
        || H.NumData == 0 || H.NumParity == 0
        || H.NumData > kMaxBlocks || H.NumParity > kMaxBlocks
        || H.NumData + H.NumParity > kMaxBlocks
        || H.Index >= H.NumParity)
      return false;
    Items.resize(H.NumData);
    CBytes b(GetSize());
    if (file.Size < b.size() || file.Size - b.size() != H.Size)
      return false;
    file.Read(0, b.data(), b.size(), true);
    if (GetU32(b.data() + b.size() - 4) != CrcCalc(b.data(), b.size() - 4))
      return false;
    memcpy(Items.data(), b.data() + sizeof(H), Items.size() * sizeof(CVolumeItem));
    for (const CVolumeItem &item : Items)
      if (item.Size > H.Size)
        return false;
    return true;
  }
};

// It reads zeros after the end of volume
static void ReadPadded(CFile &file, UInt64 pos, UInt64 start, UInt64 size, Byte *data, size_t cur)
{
  const size_t n = pos >= size ? 0 : (size_t)std::min(size - pos, (UInt64)cur);
  if (n)
    file.Read(start + pos, data, n);
  memset(data + n, 0, cur - n);
}

static void CalcFileSha(CFile &file, UInt64 pos, Byte *digest, CProgress &progress)
{
  CSha256 sha;
  Sha256_Init(&sha);
  CBytes buf(1 << 22);
  while (pos < file.Size)
  {
    const size_t cur = (size_t)std::min(file.Size - pos, (UInt64)buf.size());
    file.Read(pos, buf.data(), cur);
    Sha256_Update(&sha, buf.data(), cur);
    pos += cur;
    progress.Add(cur);
  }
  Sha256_Final(&sha, digest);
}


static void CreateVolumes(const FString &path, unsigned numParity, CStdOutStream &so)
{
  FString base;
  if (!GetVolBase(path, base))
    Error("Recovery volumes can be created only for multi-volume archives (name.7z.001)", path);
  std::vector<std::unique_ptr<CFile>> files;
  UInt64 maxSize = 0, total = 0;
  while (NFind::DoesFileExist_FollowLink(GetVolPath(base, (unsigned)files.size())))
  {
    files.emplace_back(new CFile);
    files.back()->Open(GetVolPath(base, (unsigned)files.size() - 1));
    maxSize = std::max(maxSize, files.back()->Size);
    total += files.back()->Size;
  }
  if (files.empty())
    Error("Cannot find the first volume", GetVolPath(base, 0));
  if (files.size() + numParity > kMaxBlocks)
    Error("The total number of volumes and recovery volumes must not exceed 255", path);

  CProgress progress(so);
  progress.Init(total);
  CVolumeTable t;
  memset(&t.H, 0, sizeof(t.H));
  memcpy(t.H.Magic, kVolumeMagic, sizeof(t.H.Magic));
  t.H.Version = kVersion;
  t.H.NumData = (UInt32)files.size();
  t.H.NumParity = numParity;
  t.H.Size = maxSize;
  t.Items.resize(files.size());

  std::vector<CSha256> sha(files.size() + numParity);
  for (CSha256 &s : sha)
    Sha256_Init(&s);
  std::vector<std::unique_ptr<CTempOut>> outs;
  for (unsigned j = 0; j < numParity; j++)
  {
    outs.emplace_back(new CTempOut);
    outs[j]->Create(GetRevPath(base, j) + kTempExt);
    const CBytes empty(t.GetSize());
    outs[j]->Write(empty.data(), empty.size());
  }
  CBytes buf((files.size() + numParity) * kVolStep);
  for (UInt64 pos = 0; pos < maxSize; pos += kVolStep)
  {
    const size_t cur = (size_t)std::min(maxSize - pos, (UInt64)kVolStep);
    std::vector<const Byte *> data;
    std::vector<Byte *> parity;
    for (size_t i = 0; i < files.size(); i++)
    {
      Byte *p = &buf[i * kVolStep];
      const UInt64 size = files[i]->Size;
      ReadPadded(*files[i], pos, 0, size, p, cur);
      data.push_back(p);
      if (pos < size)
        progress.Add(std::min(size - pos, (UInt64)cur));
    }
    for (size_t j = 0; j < numParity; j++)
      parity.push_back(&buf[(files.size() + j) * kVolStep]);
    Encode(data, parity, cur);
    ParallelFor(sha.size(), [&](size_t i)
    {
      const UInt64 size = i < files.size() ? files[i]->Size : maxSize;
      if (pos < size)
        Sha256_Update(&sha[i], &buf[i * kVolStep], (size_t)std::min(size - pos, (UInt64)cur));
    });
    for (size_t j = 0; j < numParity; j++)
      outs[j]->Write(parity[j], cur);
  }
  for (size_t i = 0; i < files.size(); i++)
  {
    t.Items[i].Size = files[i]->Size;
    Sha256_Final(&sha[i], t.Items[i].Sha);
  }
  for (unsigned j = 0; j < numParity; j++)
  {
    t.H.Index = j;
    Sha256_Final(&sha[files.size() + j], t.H.Sha);
    const CBytes table = t.Get();
    outs[j]->Write(0, table.data(), table.size());
    outs[j]->Close();
  }
  progress.Finish();
  for (unsigned j = 0; j < numParity; j++)
  {
    outs[j]->Rename(GetRevPath(base, j));
    so << "Recovery volume = " << fs2us(GetRevPath(base, j)) << endl;
  }
}


static bool GetRevFiles(const FString &base, FStringVector &paths)
{
  const int slash = base.ReverseFind_PathSepar();
  const FString prefix = base.Left((unsigned)(slash + 1));
  FString revPrefix = base.Ptr((unsigned)(slash + 1));
  revPrefix += ".rev";
  NFind::CEnumerator enumerator;
  enumerator.SetDirPrefix(prefix);
  NFind::CFileInfo fi;
  while (enumerator.Next(fi))
    if (!fi.IsDir() && fi.Name.Len() > revPrefix.Len()
        && MyStringCompareNoCase(fi.Name.Left(revPrefix.Len()), revPrefix) == 0)
    {
      FString b;
      if (GetVolBase(fi.Name, b))
        paths.Add(prefix + fi.Name);
    }
  return !paths.IsEmpty();
}


static int RepairVolumes(const FString &base, CStdOutStream &so)
{
  FStringVector paths;
  if (!GetRevFiles(base, paths))
  {
    so << "There are no recovery volumes : " << fs2us(base) << endl;
    return 2;
  }
  CProgress progress(so);

  CVolumeTable t;
  bool defined = false;
  std::vector<std::unique_ptr<CFile>> revs;
  std::vector<unsigned> revIdx;
  FOR_VECTOR (i, paths)
  {
    std::unique_ptr<CFile> f(new CFile);
    f->Open(paths[i]);
    CVolumeTable cur;
    if (!cur.Parse(*f))
    {
      so << "Damaged recovery volume : " << fs2us(paths[i]) << endl;
      continue;
    }
    if (!defined)
      t = cur;
    else if (cur.H.NumData != t.H.NumData || cur.H.NumParity != t.H.NumParity || cur.H.Size != t.H.Size
        || memcmp(cur.Items.data(), t.Items.data(), t.Items.size() * sizeof(CVolumeItem)) != 0)
    {
      so << "Recovery volume from another archive : " << fs2us(paths[i]) << endl;
      continue;
    }
    defined = true;
    if (std::find(revIdx.begin(), revIdx.end(), cur.H.Index) != revIdx.end())
      continue;
    Byte digest[SHA256_DIGEST_SIZE];
    progress.Init(f->Size);
    CalcFileSha(*f, cur.GetSize(), digest, progress);
    progress.Finish();
    if (memcmp(digest, cur.H.Sha, sizeof(digest)) != 0)
    {
      so << "Damaged recovery volume : " << fs2us(paths[i]) << endl;
      continue;
    }
    revIdx.push_back(cur.H.Index);
    revs.push_back(std::move(f));
  }
  if (!defined)
    return 2;

  const unsigned k = t.H.NumData;
  std::vector<std::unique_ptr<CFile>> files(k);
  std::vector<unsigned> lost;
  std::vector<bool> exists(k);
  progress.Init(t.H.Size * k);
  for (unsigned i = 0; i < k; i++)
  {
    const FString path = GetVolPath(base, i);
    bool ok = false;
    if (NFind::DoesFileExist_FollowLink(path))
    {
      exists[i] = true;
      files[i].reset(new CFile);
      files[i]->Open(path);
      if (files[i]->Size == t.Items[i].Size)
      {
        Byte digest[SHA256_DIGEST_SIZE];
        try
        {
          CalcFileSha(*files[i], 0, digest, progress);
          ok = memcmp(digest, t.Items[i].Sha, sizeof(digest)) == 0;
        }
        catch(const UString &) {} // unreadable volume
      }
    }
    if (!ok)
    {
      files[i].reset();
      lost.push_back(i);
    }
  }
  progress.Finish();
  if (lost.empty())
  {
    so << "All volumes are correct" << endl;
    return 0;
  }
  if (lost.size() > revs.size())
  {
    so << "Missing or damaged volumes: " << (UInt64)lost.size()
       << ". Correct recovery volumes: " << (UInt64)revs.size() << ". It's not enough" << endl;
    return 2;
  }

  progress.Init(t.H.Size);
  std::vector<std::unique_ptr<CTempOut>> outs;
  std::vector<CSha256> sha(lost.size());
  for (size_t i = 0; i < lost.size(); i++)
  {
    outs.emplace_back(new CTempOut);
    outs[i]->Create(GetVolPath(base, lost[i]) + kTempExt);
    Sha256_Init(&sha[i]);
  }
  CBytes buf((k + lost.size()) * kVolStep);
  std::vector<Byte *> data, parity;
  for (size_t i = 0; i < k; i++)
    data.push_back(&buf[i * kVolStep]);
  for (size_t j = 0; j < lost.size(); j++)
    parity.push_back(&buf[(k + j) * kVolStep]);
  for (UInt64 pos = 0; pos < t.H.Size; pos += kVolStep)
  {
    const size_t cur = (size_t)std::min(t.H.Size - pos, (UInt64)kVolStep);
    for (unsigned i = 0; i < k; i++)
      if (files[i])
        ReadPadded(*files[i], pos, 0, t.Items[i].Size, data[i], cur);
    for (size_t j = 0; j < lost.size(); j++)
      revs[j]->Read(t.GetSize() + pos, parity[j], cur);
    if (!Decode(data, lost, revIdx, parity, cur))
      return 2;
    for (size_t i = 0; i < lost.size(); i++)
    {
      const UInt64 size = t.Items[lost[i]].Size;
      if (pos >= size)
        continue;
      const size_t n = (size_t)std::min(size - pos, (UInt64)cur);
      Sha256_Update(&sha[i], data[lost[i]], n);
      outs[i]->Write(data[lost[i]], n);
    }
    progress.Add(cur);
  }
  for (size_t i = 0; i < lost.size(); i++)
  {
    Byte digest[SHA256_DIGEST_SIZE];
    Sha256_Final(&sha[i], digest);
    if (memcmp(digest, t.Items[lost[i]].Sha, sizeof(digest)) != 0)
      Error("Checksum error in restored data", GetVolPath(base, lost[i]));
    outs[i]->Close();
  }
  progress.Finish();
  for (size_t i = 0; i < lost.size(); i++)
  {
    const FString path = GetVolPath(base, lost[i]);
    if (exists[lost[i]])
    {
      // we keep damaged volume
      FString bad = path + FTEXT(".bad");
      for (unsigned n = 2; NFind::DoesFileOrDirExist(bad); n++)
      {
        bad = path + FTEXT(".bad");
        bad.Add_UInt32(n);
      }
      if (!NDir::MyMoveFile(path, bad))
        SystemError(path);
    }
    outs[i]->Rename(path);
    so << "Repaired volume = " << fs2us(path) << endl;
  }
  return 0;
}


bool IsCommand(const UString &s)
{
  for (const char *c : kCommands)
    if (s.IsEqualTo_Ascii_NoCase(c))
      return true;
  return false;
}


int Main(const UStringVector &args, CStdOutStream &so)
{
  const UString &command = args[0];
  const bool isVolumes = command.IsEqualTo_Ascii_NoCase("rv");
  UInt32 number = isVolumes ? 1 : 5;
  int res = 0;
  try
  {
    UStringVector names;
    bool switches = true;
    for (unsigned i = 1; i < args.Size(); i++)
    {
      const UString &s = args[i];
      if (switches && s == L"--")
        switches = false;
      else if (switches && s.IsEqualTo_Ascii_NoCase("-sccUTF-8"))
        so.CodePage = CP_UTF8;
      else if (switches && s.IsPrefixedBy_Ascii_NoCase("-n"))
      {
        const wchar_t *end;
        number = ConvertStringToUInt32(s.Ptr(2), &end);
        if (s.Len() == 2 || *end != 0 || number == 0 || number > 100)
          throw UString("The number must be in the range 1 - 100");
      }
      else if (switches && s.Len() > 1 && s[0] == L'-')
        throw UString("Unknown switch: ") + s;
      else
        names.Add(s);
    }
    if (names.IsEmpty())
      throw UString("Cannot find archive name");

    FOR_VECTOR (i, names)
    {
      FString path;
      if (!NDir::MyGetFullPathName(us2fs(names[i]), path))
        SystemError(us2fs(names[i]));
      if (isVolumes)
        CreateVolumes(path, number, so);
      else if (command.IsEqualTo_Ascii_NoCase("rr"))
        ChangeRecord(path, number, so);
      else if (command.IsEqualTo_Ascii_NoCase("rr-"))
        ChangeRecord(path, 0, so);
      else if (command.IsEqualTo_Ascii_NoCase("ri"))
      {
        if (!ShowInfo(path, so))
          res = 1;
      }
      else
      {
        FString base;
        const int r = GetVolBase(path, base) ? RepairVolumes(base, so) : RepairRecord(path, so);
        if (r > res)
          res = r;
      }
    }
  }
  catch(const UString &s)
  {
    so << endl << "ERROR: " << s << endl;
    res = 2;
  }
  catch(const std::exception &)
  {
    so << endl << "ERROR: Can't allocate required memory" << endl;
    res = 8;
  }
  so.Flush();
  return res;
}

}
