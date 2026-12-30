// Recovery.h : recovery records and recovery volumes

#ifndef ZIP7_INC_RECOVERY_H
#define ZIP7_INC_RECOVERY_H

#include "../../Common/MyString.h"
#include "../../Common/StdOutStream.h"

namespace NRecovery {

extern const char * const kHelp;

bool IsCommand(const UString &s);

// args[0] is the name of command. It returns exit code of program.
int Main(const UStringVector &args, CStdOutStream &so);

}

#endif
