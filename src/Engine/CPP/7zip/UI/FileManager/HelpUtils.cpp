// HelpUtils.cpp

#include "StdAfx.h"

#include "../../../Windows/DLL.h"

#include "HelpUtils.h"

// 7-Zip's .chm manual is not part of its source package, so all help opens readme.txt.
void ShowHelpWindow(LPCSTR /* topicFile */)
{
  const UString path = fs2us(NWindows::NDLL::GetModuleDirPrefix()) + L"readme.txt";
  ::ShellExecuteW(NULL, L"open", path, NULL, NULL, SW_SHOWNORMAL);
}
