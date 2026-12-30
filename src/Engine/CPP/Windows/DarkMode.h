// Windows/DarkMode.h

#ifndef ZIP7_INC_WINDOWS_DARK_MODE_H
#define ZIP7_INC_WINDOWS_DARK_MODE_H

#include "../Common/MyWindows.h"
#include "../Common/MyTypes.h"

namespace NWindows {
namespace NDarkMode {

bool IsDark();

// Themes all dialogs and message boxes that will be created in current thread.
void InitThread();

// Themes window and all its children. Call it again after new children were created.
void ApplyToWindow(HWND hwnd);

// Rereads settings, and updates existing windows of current thread.
void Reload();

}}

#endif
