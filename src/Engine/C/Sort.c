/* Sort.c -- Sort functions
: Igor Pavlov : Public domain */

#include "Precomp.h"

#include "Sort.h"

static void SiftDown(UInt32 *p, size_t root, size_t end)
{
  const UInt32 val = p[root];
  for (;;)
  {
    size_t child = root * 2 + 1;
    if (child >= end)
      break;
    if (child + 1 < end && p[child] < p[child + 1])
      child++;
    if (val >= p[child])
      break;
    p[root] = p[child];
    root = child;
  }
  p[root] = val;
}

void Z7_FASTCALL HeapSort(UInt32 *p, size_t size)
{
  size_t i;
  if (size < 2)
    return;
  for (i = size / 2; i > 0;)
    SiftDown(p, --i, size);
  for (i = size; i > 1;)
  {
    const UInt32 val = p[0];
    i--;
    p[0] = p[i];
    p[i] = val;
    SiftDown(p, 0, i);
  }
}
