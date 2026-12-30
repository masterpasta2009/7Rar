// Windows/DarkMode.cpp

/*
  Win32 has no public API for dark common controls. We use:
    - dark themes that are included in Windows ("DarkMode_Explorer" and others),
    - uxtheme functions that are exported only by ordinal (Windows 10 1903+),
    - own painting for the controls that have no dark theme:
      menu bar, tabs, status bar, group boxes, and text of check boxes.
  If something is missing in the system, the program just stays light.
*/

#include "StdAfx.h"

#include <uxtheme.h>
#include <vssym32.h>
#include <dwmapi.h>

#include "../Common/MyString.h"

#include "DarkMode.h"
#include "Registry.h"

#pragma comment(lib, "uxtheme.lib")
#pragma comment(lib, "dwmapi.lib")

#ifndef TBCDRF_USECDCOLORS
#define TBCDRF_USECDCOLORS 0x00800000
#endif

extern HINSTANCE g_hInstance;

namespace NWindows {
namespace NDarkMode {

static const COLORREF kColor_Back     = RGB( 32,  32,  32);
static const COLORREF kColor_Window   = RGB( 25,  25,  25);
static const COLORREF kColor_Edit     = RGB( 45,  45,  45);
static const COLORREF kColor_Hot      = RGB( 62,  62,  62);
static const COLORREF kColor_Border   = RGB( 85,  85,  85);
static const COLORREF kColor_Text     = RGB(240, 240, 240);
static const COLORREF kColor_Disabled = RGB(140, 140, 140);
static const COLORREF kColor_Select   = RGB(  0,  84, 153);


typedef BOOL (WINAPI *Func_AllowDarkModeForWindow)(HWND hwnd, BOOL allow);
typedef int  (WINAPI *Func_SetPreferredAppMode)(int mode);
typedef void (WINAPI *Func_Void)();

static Func_AllowDarkModeForWindow f_AllowDarkModeForWindow;
static Func_SetPreferredAppMode f_SetPreferredAppMode;
static Func_Void f_FlushMenuThemes;
static Func_Void f_RefreshImmersiveColorPolicyState;

static bool g_Supported = false;
static volatile bool g_Dark = false;

static HBRUSH g_Brush_Back;
static HBRUSH g_Brush_Window;
static HBRUSH g_Brush_Edit;
static HBRUSH g_Brush_Hot;
static HBRUSH g_Brush_Border;
static HBRUSH g_Brush_Select;

bool IsDark() { return g_Dark; }

static bool IsHighContrast()
{
  HIGHCONTRASTW hc;
  memset(&hc, 0, sizeof(hc));
  hc.cbSize = sizeof(hc);
  return SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(hc), &hc, 0)
      && (hc.dwFlags & HCF_HIGHCONTRASTON) != 0;
}

static bool IsSystemDark()
{
  NRegistry::CKey key;
  UInt32 v = 1;
  if (key.Open(HKEY_CURRENT_USER,
      TEXT("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"), KEY_READ) == ERROR_SUCCESS)
    if (key.GetValue_UInt32_IfOk(TEXT("AppsUseLightTheme"), v) != ERROR_SUCCESS)
      v = 1;
  return v == 0;
}

static void UpdateState()
{
  if (!g_Supported)
    return;
  g_Dark = !IsHighContrast() && IsSystemDark();
  f_SetPreferredAppMode(1); // AllowDark (follow system)
  if (f_RefreshImmersiveColorPolicyState)
    f_RefreshImmersiveColorPolicyState();
  if (f_FlushMenuThemes)
    f_FlushMenuThemes();
}

static bool Init()
{
  typedef LONG (WINAPI *Func_RtlGetVersion)(OSVERSIONINFOW *);
  const Func_RtlGetVersion f_RtlGetVersion = (Func_RtlGetVersion)(void *)
      GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetVersion");
  OSVERSIONINFOW vi;
  memset(&vi, 0, sizeof(vi));
  vi.dwOSVersionInfoSize = sizeof(vi);
  // the meaning of ordinal 135 was changed in build 18362
  if (!f_RtlGetVersion || f_RtlGetVersion(&vi) != 0 || vi.dwBuildNumber < 18362)
    return false;
  const HMODULE lib = GetModuleHandleW(L"uxtheme.dll");
  if (!lib)
    return false;
  f_RefreshImmersiveColorPolicyState = (Func_Void)(void *)GetProcAddress(lib, MAKEINTRESOURCEA(104));
  f_AllowDarkModeForWindow = (Func_AllowDarkModeForWindow)(void *)GetProcAddress(lib, MAKEINTRESOURCEA(133));
  f_SetPreferredAppMode = (Func_SetPreferredAppMode)(void *)GetProcAddress(lib, MAKEINTRESOURCEA(135));
  f_FlushMenuThemes = (Func_Void)(void *)GetProcAddress(lib, MAKEINTRESOURCEA(136));
  if (!f_AllowDarkModeForWindow || !f_SetPreferredAppMode)
    return false;
  g_Brush_Back   = CreateSolidBrush(kColor_Back);
  g_Brush_Window = CreateSolidBrush(kColor_Window);
  g_Brush_Edit   = CreateSolidBrush(kColor_Edit);
  g_Brush_Hot    = CreateSolidBrush(kColor_Hot);
  g_Brush_Border = CreateSolidBrush(kColor_Border);
  g_Brush_Select = CreateSolidBrush(kColor_Select);
  g_Supported = true;
  UpdateState();
  return true;
}


static bool IsClass(HWND hwnd, const wchar_t *name)
{
  wchar_t s[64];
  return GetClassNameW(hwnd, s, Z7_ARRAY_SIZE(s)) != 0
      && lstrcmpiW(s, name) == 0;
}

static void GetText(HWND hwnd, UString &s)
{
  const int len = GetWindowTextLengthW(hwnd);
  if (len > 0)
  {
    const int len2 = GetWindowTextW(hwnd, s.GetBuf((unsigned)len), len + 1);
    s.ReleaseBuf_SetEnd((unsigned)len2);
  }
}

static HFONT GetFont(HWND hwnd)
{
  HFONT font = (HFONT)SendMessageW(hwnd, WM_GETFONT, 0, 0);
  return font ? font : (HFONT)GetStockObject(DEFAULT_GUI_FONT);
}

static bool GetCtlColor(UINT message, HDC hdc, LRESULT &res)
{
  HBRUSH brush = g_Brush_Back;
  COLORREF back = kColor_Back;
  switch (message)
  {
    case WM_CTLCOLOREDIT:
    case WM_CTLCOLORLISTBOX:
      brush = g_Brush_Edit;
      back = kColor_Edit;
      break;
    case WM_CTLCOLORDLG:
    case WM_CTLCOLORSTATIC:
    case WM_CTLCOLORBTN:
      break;
    default:
      return false;
  }
  SetTextColor(hdc, kColor_Text);
  SetBkColor(hdc, back);
  res = (LRESULT)brush;
  return true;
}


// ---------- Check boxes and radio buttons ----------

static bool DrawCheckBox(const NMCUSTOMDRAW *cd)
{
  const HWND hwnd = cd->hdr.hwndFrom;
  const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
  int part;
  switch (style & BS_TYPEMASK)
  {
    case BS_CHECKBOX:
    case BS_AUTOCHECKBOX:
    case BS_3STATE:
    case BS_AUTO3STATE:
      part = BP_CHECKBOX;
      break;
    case BS_RADIOBUTTON:
    case BS_AUTORADIOBUTTON:
      part = BP_RADIOBUTTON;
      break;
    default:
      return false;
  }
  if (style & BS_PUSHLIKE)
    return false;
  const HTHEME theme = OpenThemeData(hwnd, L"Button");
  if (!theme)
    return false;

  const bool enabled = IsWindowEnabled(hwnd) != FALSE;
  const LRESULT check = SendMessageW(hwnd, BM_GETCHECK, 0, 0);
  const int state = 1 + (check == BST_CHECKED ? 4 : check == BST_INDETERMINATE ? 8 : 0)
      + (!enabled ? 3 : (cd->uItemState & CDIS_SELECTED) ? 2 : (cd->uItemState & CDIS_HOT) ? 1 : 0);

  RECT rc;
  GetClientRect(hwnd, &rc);
  FillRect(cd->hdc, &rc, g_Brush_Back);

  const HGDIOBJ oldFont = SelectObject(cd->hdc, GetFont(hwnd));
  SIZE size;
  if (GetThemePartSize(theme, cd->hdc, part, state, NULL, TS_DRAW, &size) != S_OK)
    size.cx = size.cy = 13;
  TEXTMETRICW tm;
  GetTextMetricsW(cd->hdc, &tm);
  const bool isMulti = (style & BS_MULTILINE) != 0;
  RECT box;
  box.left = 0;
  box.top = isMulti ? (tm.tmHeight - size.cy) / 2 : (rc.bottom - size.cy) / 2;
  if (box.top < 0)
    box.top = 0;
  box.right = size.cx;
  box.bottom = box.top + size.cy;
  DrawThemeBackground(theme, cd->hdc, part, state, &box, NULL);
  CloseThemeData(theme);

  UString s;
  GetText(hwnd, s);
  RECT text = rc;
  text.left = size.cx + tm.tmAveCharWidth / 2 + 1;
  UINT flags = isMulti ? (DT_WORDBREAK | DT_LEFT) : (DT_SINGLELINE | DT_LEFT | DT_VCENTER);
  const LRESULT ui = SendMessageW(hwnd, WM_QUERYUISTATE, 0, 0);
  if (ui & UISF_HIDEACCEL)
    flags |= DT_HIDEPREFIX;
  SetBkMode(cd->hdc, TRANSPARENT);
  SetTextColor(cd->hdc, enabled ? kColor_Text : kColor_Disabled);
  DrawTextW(cd->hdc, s, (int)s.Len(), &text, flags);
  if (GetFocus() == hwnd && !(ui & UISF_HIDEFOCUS))
  {
    RECT focus = text;
    DrawTextW(cd->hdc, s, (int)s.Len(), &focus, flags | DT_CALCRECT);
    if (!isMulti)
      OffsetRect(&focus, 0, (rc.bottom - (focus.bottom - focus.top)) / 2 - focus.top);
    InflateRect(&focus, 1, 0);
    SetTextColor(cd->hdc, kColor_Text);
    SetBkColor(cd->hdc, kColor_Back);
    DrawFocusRect(cd->hdc, &focus);
  }
  SelectObject(cd->hdc, oldFont);
  return true;
}


// It processes the notifications that children send to parent window.
static bool OnNotify(const NMHDR *hdr, LRESULT &res)
{
  if (hdr->code != (UINT)NM_CUSTOMDRAW)
    return false;
  if (IsClass(hdr->hwndFrom, WC_BUTTONW))
  {
    const NMCUSTOMDRAW *cd = (const NMCUSTOMDRAW *)(const void *)hdr;
    if (cd->dwDrawStage != CDDS_PREPAINT || !DrawCheckBox(cd))
      return false;
    res = CDRF_SKIPDEFAULT;
    return true;
  }
  if (IsClass(hdr->hwndFrom, TOOLBARCLASSNAMEW))
  {
    NMTBCUSTOMDRAW *cd = (NMTBCUSTOMDRAW *)(void *)hdr;
    if (cd->nmcd.dwDrawStage == CDDS_PREPAINT)
    {
      RECT rc;
      GetClientRect(hdr->hwndFrom, &rc);
      FillRect(cd->nmcd.hdc, &rc, g_Brush_Back);
      res = CDRF_NOTIFYITEMDRAW;
      return true;
    }
    if (cd->nmcd.dwDrawStage == CDDS_ITEMPREPAINT)
    {
      cd->clrText = kColor_Text;
      cd->clrTextHighlight = kColor_Text;
      if (cd->nmcd.uItemState & (CDIS_HOT | CDIS_SELECTED))
        FillRect(cd->nmcd.hdc, &cd->nmcd.rc, g_Brush_Hot);
      res = TBCDRF_USECDCOLORS | TBCDRF_NOBACKGROUND;
      return true;
    }
  }
  return false;
}


// ---------- Group box ----------

static LRESULT CALLBACK GroupBoxProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR)
{
  if (message == WM_NCDESTROY)
    RemoveWindowSubclass(hwnd, GroupBoxProc, id);
  else if (g_Dark && message == WM_ERASEBKGND)
    return TRUE;
  else if (g_Dark && message == WM_PAINT)
  {
    PAINTSTRUCT ps;
    const HDC hdc = BeginPaint(hwnd, &ps);
    const HGDIOBJ oldFont = SelectObject(hdc, GetFont(hwnd));
    RECT rc;
    GetClientRect(hwnd, &rc);
    TEXTMETRICW tm;
    GetTextMetricsW(hdc, &tm);
    UString s;
    GetText(hwnd, s);
    RECT frame = rc;
    frame.top += tm.tmHeight / 2;
    FrameRect(hdc, &frame, g_Brush_Border);
    if (!s.IsEmpty())
    {
      RECT text = rc;
      text.left += tm.tmAveCharWidth + 2;
      text.bottom = text.top + tm.tmHeight;
      DrawTextW(hdc, s, (int)s.Len(), &text, DT_SINGLELINE | DT_LEFT | DT_CALCRECT);
      RECT back = text;
      InflateRect(&back, 2, 0);
      FillRect(hdc, &back, g_Brush_Back);
      SetBkMode(hdc, TRANSPARENT);
      SetTextColor(hdc, IsWindowEnabled(hwnd) ? kColor_Text : kColor_Disabled);
      DrawTextW(hdc, s, (int)s.Len(), &text, DT_SINGLELINE | DT_LEFT);
    }
    SelectObject(hdc, oldFont);
    EndPaint(hwnd, &ps);
    return 0;
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


// ---------- Tab control ----------

static LRESULT CALLBACK TabProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR)
{
  if (message == WM_NCDESTROY)
    RemoveWindowSubclass(hwnd, TabProc, id);
  else if (g_Dark && message == WM_ERASEBKGND)
    return TRUE;
  else if (g_Dark && message == WM_PAINT)
  {
    PAINTSTRUCT ps;
    const HDC hdc = BeginPaint(hwnd, &ps);
    const HGDIOBJ oldFont = SelectObject(hdc, GetFont(hwnd));
    RECT rc;
    GetClientRect(hwnd, &rc);
    FillRect(hdc, &rc, g_Brush_Back);
    const int num = TabCtrl_GetItemCount(hwnd);
    const int cur = TabCtrl_GetCurSel(hwnd);
    RECT body = rc;
    TabCtrl_AdjustRect(hwnd, FALSE, &body);
    RECT frame = rc;
    frame.top = body.top - 2;
    FrameRect(hdc, &frame, g_Brush_Border);
    SetBkMode(hdc, TRANSPARENT);
    SetTextColor(hdc, kColor_Text);
    for (int i = 0; i < num; i++)
    {
      RECT r;
      if (!TabCtrl_GetItemRect(hwnd, i, &r))
        continue;
      wchar_t s[128];
      TCITEMW item;
      item.mask = TCIF_TEXT;
      item.pszText = s;
      item.cchTextMax = Z7_ARRAY_SIZE(s);
      s[0] = 0;
      SendMessageW(hwnd, TCM_GETITEMW, (WPARAM)i, (LPARAM)&item);
      r.right++;
      FillRect(hdc, &r, i == cur ? g_Brush_Hot : g_Brush_Back);
      FrameRect(hdc, &r, g_Brush_Border);
      DrawTextW(hdc, item.pszText, -1, &r, DT_SINGLELINE | DT_CENTER | DT_VCENTER);
      if (i == cur && GetFocus() == hwnd
          && !(SendMessageW(hwnd, WM_QUERYUISTATE, 0, 0) & UISF_HIDEFOCUS))
      {
        InflateRect(&r, -3, -3);
        SetBkColor(hdc, kColor_Hot);
        DrawFocusRect(hdc, &r);
      }
    }
    SelectObject(hdc, oldFont);
    EndPaint(hwnd, &ps);
    return 0;
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


// ---------- Status bar ----------

static LRESULT CALLBACK StatusProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR)
{
  if (message == WM_NCDESTROY)
    RemoveWindowSubclass(hwnd, StatusProc, id);
  else if (g_Dark && message == WM_ERASEBKGND)
    return TRUE;
  else if (g_Dark && message == WM_PAINT)
  {
    PAINTSTRUCT ps;
    const HDC hdc = BeginPaint(hwnd, &ps);
    const HGDIOBJ oldFont = SelectObject(hdc, GetFont(hwnd));
    RECT rc;
    GetClientRect(hwnd, &rc);
    FillRect(hdc, &rc, g_Brush_Back);
    RECT line = rc;
    line.bottom = line.top + 1;
    FillRect(hdc, &line, g_Brush_Border);
    SetBkMode(hdc, TRANSPARENT);
    SetTextColor(hdc, kColor_Text);
    const LRESULT num = SendMessageW(hwnd, SB_GETPARTS, 0, 0);
    for (LRESULT i = 0; i < num; i++)
    {
      RECT r;
      if (!SendMessageW(hwnd, SB_GETRECT, (WPARAM)i, (LPARAM)&r))
        continue;
      const unsigned len = LOWORD(SendMessageW(hwnd, SB_GETTEXTLENGTHW, (WPARAM)i, 0));
      UString s;
      SendMessageW(hwnd, SB_GETTEXTW, (WPARAM)i, (LPARAM)s.GetBuf(len));
      s.ReleaseBuf_CalcLen(len);
      RECT sep = r;
      sep.left = sep.right - 1;
      if (i + 1 < num)
        FillRect(hdc, &sep, g_Brush_Border);
      r.left += 4;
      r.right -= 4;
      DrawTextW(hdc, s, (int)s.Len(), &r, DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
    }
    SelectObject(hdc, oldFont);
    EndPaint(hwnd, &ps);
    return 0;
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


// ---------- List view : header text and label editor ----------

static LRESULT CALLBACK ListViewProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR)
{
  if (message == WM_NCDESTROY)
    RemoveWindowSubclass(hwnd, ListViewProc, id);
  else if (g_Dark)
  {
    LRESULT res;
    if (message == WM_CTLCOLOREDIT && GetCtlColor(message, (HDC)wParam, res))
      return res;
    if (message == WM_NOTIFY)
    {
      const NMCUSTOMDRAW *cd = (const NMCUSTOMDRAW *)lParam;
      if (cd->hdr.code == (UINT)NM_CUSTOMDRAW && cd->hdr.hwndFrom == ListView_GetHeader(hwnd))
      {
        if (cd->dwDrawStage == CDDS_PREPAINT)
          return CDRF_NOTIFYITEMDRAW;
        if (cd->dwDrawStage == CDDS_ITEMPREPAINT)
        {
          SetTextColor(cd->hdc, kColor_Text);
          return CDRF_DODEFAULT;
        }
      }
    }
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


// ---------- ComboBoxEx : it draws items with system colors ----------

static void DrawComboItem(HWND hwnd, const DRAWITEMSTRUCT *dis)
{
  const bool isEdit = (dis->itemState & ODS_COMBOBOXEDIT) != 0;
  const bool isSelected = (dis->itemState & ODS_SELECTED) != 0 && !isEdit;
  FillRect(dis->hDC, &dis->rcItem, isSelected ? g_Brush_Select : g_Brush_Edit);

  wchar_t s[1024];
  s[0] = 0;
  COMBOBOXEXITEMW item;
  memset(&item, 0, sizeof(item));
  item.mask = CBEIF_TEXT | CBEIF_IMAGE | CBEIF_INDENT;
  item.iItem = isEdit ? -1 : (INT_PTR)(int)dis->itemID;
  item.pszText = s;
  item.cchTextMax = Z7_ARRAY_SIZE(s);
  if (!SendMessageW(hwnd, CBEM_GETITEMW, 0, (LPARAM)&item))
    return;

  RECT r = dis->rcItem;
  r.left += 3;
  if (!isEdit)
    r.left += item.iIndent * 10;
  const HIMAGELIST images = (HIMAGELIST)SendMessageW(hwnd, CBEM_GETIMAGELIST, 0, 0);
  int cx = 0, cy = 0;
  if (images && ImageList_GetIconSize(images, &cx, &cy))
  {
    if (item.iImage >= 0)
      ImageList_Draw(images, item.iImage, dis->hDC, r.left, (r.top + r.bottom - cy) / 2, ILD_TRANSPARENT);
    r.left += cx + 4;
  }
  // the text of edit part is drawn by child edit control
  if (isEdit && SendMessageW(hwnd, CBEM_GETEDITCONTROL, 0, 0))
    return;
  SetBkMode(dis->hDC, TRANSPARENT);
  SetTextColor(dis->hDC, kColor_Text);
  DrawTextW(dis->hDC, item.pszText, -1, &r, DT_SINGLELINE | DT_VCENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
}

static LRESULT CALLBACK ComboExProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR)
{
  if (message == WM_NCDESTROY)
    RemoveWindowSubclass(hwnd, ComboExProc, id);
  else if (g_Dark)
  {
    LRESULT res;
    if (GetCtlColor(message, (HDC)wParam, res))
      return res;
    if (message == WM_DRAWITEM)
    {
      DrawComboItem(hwnd, (const DRAWITEMSTRUCT *)lParam);
      return TRUE;
    }
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


// ---------- Menu bar ----------

#define MY_WM_UAHDRAWMENU      0x0091
#define MY_WM_UAHDRAWMENUITEM  0x0092

struct CUahMenu
{
  HMENU hmenu;
  HDC hdc;
  DWORD flags;
};

struct CUahDrawMenuItem
{
  DRAWITEMSTRUCT dis;
  CUahMenu um;
  int position;
  // there are also size fields that we don't use
};

static void DrawMenuBar_Back(HWND hwnd, const CUahMenu *um)
{
  MENUBARINFO mbi;
  mbi.cbSize = sizeof(mbi);
  RECT rcWindow;
  if (!GetMenuBarInfo(hwnd, OBJID_MENU, 0, &mbi) || !GetWindowRect(hwnd, &rcWindow))
    return;
  RECT rc = mbi.rcBar;
  OffsetRect(&rc, -rcWindow.left, -rcWindow.top);
  FillRect(um->hdc, &rc, g_Brush_Back);
}

static void DrawMenuBar_Item(CUahDrawMenuItem *mi)
{
  wchar_t s[256];
  s[0] = 0;
  MENUITEMINFOW mii;
  memset(&mii, 0, sizeof(mii));
  mii.cbSize = sizeof(mii);
  mii.fMask = MIIM_STRING;
  mii.dwTypeData = s;
  mii.cch = Z7_ARRAY_SIZE(s) - 1;
  GetMenuItemInfoW(mi->um.hmenu, (UINT)mi->position, TRUE, &mii);
  const UINT state = mi->dis.itemState;
  RECT rc = mi->dis.rcItem;
  FillRect(mi->um.hdc, &rc, (state & (ODS_HOTLIGHT | ODS_SELECTED)) ? g_Brush_Hot : g_Brush_Back);
  SetBkMode(mi->um.hdc, TRANSPARENT);
  SetTextColor(mi->um.hdc, (state & (ODS_GRAYED | ODS_DISABLED | ODS_INACTIVE)) ? kColor_Disabled : kColor_Text);
  DrawTextW(mi->um.hdc, s, -1, &rc, DT_CENTER | DT_SINGLELINE | DT_VCENTER
      | ((state & ODS_NOACCEL) ? DT_HIDEPREFIX : 0));
}

// The system draws light line between menu bar and client area
static void DrawMenuBar_Line(HWND hwnd)
{
  if (!GetMenu(hwnd))
    return;
  RECT rc, rcWindow;
  GetClientRect(hwnd, &rc);
  MapWindowPoints(hwnd, NULL, (POINT *)&rc, 2);
  GetWindowRect(hwnd, &rcWindow);
  OffsetRect(&rc, -rcWindow.left, -rcWindow.top);
  rc.bottom = rc.top;
  rc.top--;
  const HDC hdc = GetWindowDC(hwnd);
  FillRect(hdc, &rc, g_Brush_Back);
  ReleaseDC(hwnd, hdc);
}


// ---------- Containers: dialogs, main window, panels, rebar ----------

static const DWORD_PTR kStateNotSet = 2;

static LRESULT CALLBACK ContainerProc(HWND hwnd, UINT message, WPARAM wParam, LPARAM lParam, UINT_PTR id, DWORD_PTR appliedState)
{
  switch (message)
  {
    case WM_NCDESTROY:
      RemoveWindowSubclass(hwnd, ContainerProc, id);
      break;
    case WM_INITDIALOG:
    {
      const LRESULT res = DefSubclassProc(hwnd, message, wParam, lParam);
      ApplyToWindow(hwnd);
      return res;
    }
    case WM_SETTINGCHANGE:
      if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) == 0)
      {
        UpdateState();
        if (appliedState != (DWORD_PTR)g_Dark)
          ApplyToWindow(hwnd);
      }
      break;
  }

  if (g_Dark)
  {
    LRESULT res;
    if (GetCtlColor(message, (HDC)wParam, res))
      return res;
    switch (message)
    {
      case WM_ERASEBKGND:
      {
        RECT rc;
        GetClientRect(hwnd, &rc);
        FillRect((HDC)wParam, &rc, g_Brush_Back);
        return TRUE;
      }
      case WM_PAINT:
        // message box and property sheet draw light areas in WM_PAINT
        if (IsClass(hwnd, L"#32770"))
        {
          PAINTSTRUCT ps;
          BeginPaint(hwnd, &ps);
          EndPaint(hwnd, &ps);
          return 0;
        }
        break;
      case WM_NOTIFY:
        if (OnNotify((const NMHDR *)lParam, res))
          return res;
        break;
      case MY_WM_UAHDRAWMENU:
        DrawMenuBar_Back(hwnd, (const CUahMenu *)lParam);
        return TRUE;
      case MY_WM_UAHDRAWMENUITEM:
        DrawMenuBar_Item((CUahDrawMenuItem *)lParam);
        return TRUE;
      case WM_NCPAINT:
      case WM_NCACTIVATE:
        res = DefSubclassProc(hwnd, message, wParam, lParam);
        DrawMenuBar_Line(hwnd);
        return res;
    }
  }
  return DefSubclassProc(hwnd, message, wParam, lParam);
}


static void SetTheme(HWND hwnd, const wchar_t *name)
{
  f_AllowDarkModeForWindow(hwnd, g_Dark);
  SetWindowTheme(hwnd, g_Dark ? name : NULL, NULL);
}

static const wchar_t * const kTheme_Explorer = L"DarkMode_Explorer";
static const wchar_t * const kTheme_CFD = L"DarkMode_CFD";

static BOOL CALLBACK ApplyToChild(HWND hwnd, LPARAM)
{
  wchar_t name[64];
  if (GetClassNameW(hwnd, name, Z7_ARRAY_SIZE(name)) == 0)
    return TRUE;
  #define IS_CLASS(s) (lstrcmpiW(name, s) == 0)
  const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);

  if (IS_CLASS(WC_BUTTONW))
  {
    SetTheme(hwnd, kTheme_Explorer);
    if ((style & BS_TYPEMASK) == BS_GROUPBOX)
      SetWindowSubclass(hwnd, GroupBoxProc, 1, 0);
  }
  else if (IS_CLASS(WC_EDITW))
    SetTheme(hwnd, (style & ES_MULTILINE) ? kTheme_Explorer : kTheme_CFD);
  else if (IS_CLASS(WC_COMBOBOXW))
  {
    SetTheme(hwnd, kTheme_CFD);
    const HWND parent = GetParent(hwnd);
    if (IsClass(parent, WC_COMBOBOXEXW))
    {
      // after theme change the icon of ComboBoxEx is not drawn until its size is changed
      RECT rc;
      GetClientRect(parent, &rc);
      const UINT flags = SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE;
      SetWindowPos(parent, NULL, 0, 0, rc.right - 1, rc.bottom, flags);
      SetWindowPos(parent, NULL, 0, 0, rc.right, rc.bottom, flags);
    }
    COMBOBOXINFO info;
    info.cbSize = sizeof(info);
    if (GetComboBoxInfo(hwnd, &info) && info.hwndList)
      SetTheme(info.hwndList, kTheme_Explorer);
  }
  else if (IS_CLASS(WC_COMBOBOXEXW))
    SetWindowSubclass(hwnd, ComboExProc, 1, 0);
  else if (IS_CLASS(WC_LISTVIEWW))
  {
    SetTheme(hwnd, kTheme_Explorer);
    if (const HWND header = ListView_GetHeader(hwnd))
      SetTheme(header, L"DarkMode_ItemsView");
    if (const HWND tips = ListView_GetToolTips(hwnd))
      SetTheme(tips, kTheme_Explorer);
    const COLORREF back = g_Dark ? kColor_Window : GetSysColor(COLOR_WINDOW);
    ListView_SetBkColor(hwnd, back);
    ListView_SetTextBkColor(hwnd, back);
    ListView_SetTextColor(hwnd, g_Dark ? kColor_Text : GetSysColor(COLOR_WINDOWTEXT));
    SetWindowSubclass(hwnd, ListViewProc, 1, 0);
  }
  else if (IS_CLASS(WC_HEADERW))
    return TRUE; // it was processed with list view
  else if (IS_CLASS(WC_TABCONTROLW))
    SetWindowSubclass(hwnd, TabProc, 1, 0);
  else if (IS_CLASS(STATUSCLASSNAMEW))
    SetWindowSubclass(hwnd, StatusProc, 1, 0);
  else if (IS_CLASS(PROGRESS_CLASSW))
    SetTheme(hwnd, L"DarkMode_CopyEngine");
  else if (IS_CLASS(TOOLBARCLASSNAMEW))
  {
    if (const HWND tips = (HWND)SendMessageW(hwnd, TB_GETTOOLTIPS, 0, 0))
      SetTheme(tips, kTheme_Explorer);
  }
  else if (IS_CLASS(WC_LISTBOXW)
      || IS_CLASS(WC_SCROLLBARW)
      || IS_CLASS(UPDOWN_CLASSW))
    SetTheme(hwnd, kTheme_Explorer);
  else if (!IS_CLASS(WC_STATICW))
    SetWindowSubclass(hwnd, ContainerProc, 1, kStateNotSet);
  InvalidateRect(hwnd, NULL, TRUE);
  return TRUE;
}

void ApplyToWindow(HWND hwnd)
{
  if (!g_Supported)
    return;
  SetWindowSubclass(hwnd, ContainerProc, 1, (DWORD_PTR)g_Dark);
  f_AllowDarkModeForWindow(hwnd, g_Dark);
  if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) == 0)
  {
    const BOOL dark = g_Dark;
    // 20 : DWMWA_USE_IMMERSIVE_DARK_MODE, 19 : in Windows 10 before 2004
    if (DwmSetWindowAttribute(hwnd, 20, &dark, sizeof(dark)) != S_OK)
      DwmSetWindowAttribute(hwnd, 19, &dark, sizeof(dark));
  }
  EnumChildWindows(hwnd, ApplyToChild, 0);
  RedrawWindow(hwnd, NULL, NULL, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
}


static LRESULT CALLBACK CbtProc(int code, WPARAM wParam, LPARAM lParam)
{
  if (code == HCBT_CREATEWND)
  {
    const HWND hwnd = (HWND)wParam;
    const CREATESTRUCTW *cs = ((const CBT_CREATEWNDW *)lParam)->lpcs;
    // Only our dialogs, message boxes (user32) and property sheets (comctl32).
    // The dialogs of shell and comdlg32 support dark mode without our help.
    if ((cs->hInstance == g_hInstance
          || cs->hInstance == GetModuleHandleW(L"user32.dll")
          || cs->hInstance == GetModuleHandleW(L"comctl32.dll"))
        && IsClass(hwnd, L"#32770"))
      SetWindowSubclass(hwnd, ContainerProc, 1, kStateNotSet);
  }
  return CallNextHookEx(NULL, code, wParam, lParam);
}

void InitThread()
{
  static const bool supported = Init();
  if (!supported)
    return;
  // the system removes the hook when thread exits
  static thread_local HHOOK hook = NULL;
  if (!hook)
    hook = SetWindowsHookExW(WH_CBT, CbtProc, NULL, GetCurrentThreadId());
}

static BOOL CALLBACK ReloadProc(HWND hwnd, LPARAM)
{
  DWORD_PTR state;
  if (GetWindowSubclass(hwnd, ContainerProc, 1, &state) && state != (DWORD_PTR)g_Dark)
    ApplyToWindow(hwnd);
  return TRUE;
}

void Reload()
{
  UpdateState();
  EnumThreadWindows(GetCurrentThreadId(), ReloadProc, 0);
}

}}
