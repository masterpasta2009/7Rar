// ZipRegistry.cpp

#include "StdAfx.h"

#include "../../../Windows/Registry.h"
#include "../../../Windows/Synchronization.h"

#include "ZipRegistry.h"

using namespace NWindows;
using namespace NRegistry;

static NSynchronization::CCriticalSection g_CS;
#define CS_LOCK NSynchronization::CCriticalSectionLock lock(g_CS);

static LONG OpenOptionsKey(CKey &key)
{
  return key.Open(HKEY_CURRENT_USER, TEXT("Software\\7Rar\\Options"), KEY_READ);
}

static void Key_Get_UInt32(CKey &key, LPCTSTR name, UInt32 &value)
{
  value = (UInt32)(Int32)-1;
  key.GetValue_UInt32_IfOk(name, value);
}

static void Key_Get_BoolPair(CKey &key, LPCTSTR name, CBoolPair &b)
{
  b.Val = false;
  b.Def = (key.GetValue_bool_IfOk(name, b.Val) == ERROR_SUCCESS);
}

static void Key_Get_BoolPair_true(CKey &key, LPCTSTR name, CBoolPair &b)
{
  b.Val = true;
  b.Def = (key.GetValue_bool_IfOk(name, b.Val) == ERROR_SUCCESS);
}

void CContextMenuInfo::Load()
{
  Cascaded.Val = true;
  Cascaded.Def = false;

  MenuIcons.Val = false;
  MenuIcons.Def = false;

  ElimDup.Val = true;
  ElimDup.Def = false;

  WriteZone = (UInt32)(Int32)-1;

  Flags = (UInt32)(Int32)-1;
  Flags_Def = false;
  
  CS_LOCK
  
  CKey key;
  if (OpenOptionsKey(key) != ERROR_SUCCESS)
    return;
  
  Key_Get_BoolPair_true(key, TEXT("CascadedMenu"), Cascaded);
  Key_Get_BoolPair_true(key, TEXT("ElimDupExtract"), ElimDup);
  Key_Get_BoolPair(key, TEXT("MenuIcons"), MenuIcons);

  Key_Get_UInt32(key, TEXT("WriteZoneIdExtract"), WriteZone);

  Flags_Def = (key.GetValue_UInt32_IfOk(TEXT("ContextMenu"), Flags) == ERROR_SUCCESS);
}

bool Read_ExplorerMenu()
{
  bool enable = true;
  CS_LOCK
  CKey key;
  if (OpenOptionsKey(key) == ERROR_SUCCESS)
    key.GetValue_bool_IfOk(TEXT("ExplorerMenu"), enable);
  return enable;
}
