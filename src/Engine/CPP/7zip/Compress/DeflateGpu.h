// DeflateGpu.h : Deflate encoder that searches for matches with Direct3D 11 compute shader

#ifndef ZIP7_INC_DEFLATE_GPU_H
#define ZIP7_INC_DEFLATE_GPU_H

#include <memory>

#include "../../Common/MyCom.h"

#include "../ICoder.h"

namespace NCompress {
namespace NDeflate {
namespace NGpu {

class CMatchFinder;

// It's not useful to send small files to GPU
const UInt32 kMinFileSize = 1 << 20;

Z7_CLASS_IMP_COM_1(
  CEncoder
  , ICompressCoder
)
  std::shared_ptr<CMatchFinder> _finder; // it's shared by all encoders of process. NULL, if GPU can't be used
  UInt32 _depth;
  UInt32 _niceLen;
public:
  CEncoder(unsigned level);
};

}}}

#endif
