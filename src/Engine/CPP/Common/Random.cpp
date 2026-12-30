// Common/Random.cpp

#include "StdAfx.h"

#include <stdlib.h>

#include "MyWindows.h"

#include "Random.h"

void CRandom::Init(unsigned seed) { srand(seed); }

void CRandom::Init()
{
  Init((unsigned)
    GetTickCount()
    );
}

int CRandom::Generate() const { return rand(); }
