// ReedSolomon.h : erasure code over GF(2^8), with Cauchy matrix

#ifndef ZIP7_INC_REED_SOLOMON_H
#define ZIP7_INC_REED_SOLOMON_H

#include <vector>

#include "../../Common/MyTypes.h"

namespace NRecovery {

// (number of data blocks) + (number of parity blocks) must not exceed it
const unsigned kMaxBlocks = 255;

// parity[j] = sum(Coef(j, i) * data[i])
void Encode(const std::vector<const Byte *> &data, const std::vector<Byte *> &parity, size_t size);

/* data[i]   : all data blocks. The blocks from (lost) are overwritten with restored data.
   parityIdx : indexes of good parity blocks, at least lost.size() items.
   parity    : good parity blocks for parityIdx. These buffers are changed. */
bool Decode(const std::vector<Byte *> &data, const std::vector<unsigned> &lost,
    const std::vector<unsigned> &parityIdx, const std::vector<Byte *> &parity, size_t size);

}

#endif
