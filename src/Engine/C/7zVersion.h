#define MY_VER_MAJOR 26
#define MY_VER_MINOR 7
#define MY_VER_BUILD 0
#define MY_7ZIP_VERSION "26.07"  // upstream 7-Zip version, also stored in the archives we write

// 7Rar version: change it here and in package/AppxManifest.xml
#define FORK_VER_MAJOR 1
#define FORK_VER_MINOR 0
#define FORK_VER_BUILD 0
#define FORK_VERSION_NUMBERS "1.0.0"
#define MY_VERSION FORK_VERSION_NUMBERS

// Windows 11 context menu package. The suffix of family is the hash of Publisher from AppxManifest.xml
#define FORK_MENU_PACKAGE_NAME "7Rar.ContextMenu"
#define FORK_MENU_PACKAGE_FAMILY FORK_MENU_PACKAGE_NAME "_3089a83327cv6"

#ifdef MY_CPU_NAME
  #define MY_VERSION_CPU MY_VERSION " (" MY_CPU_NAME ", based on 7-Zip " MY_7ZIP_VERSION ")"
#else
  #define MY_VERSION_CPU MY_VERSION " (based on 7-Zip " MY_7ZIP_VERSION ")"
#endif

#define MY_DATE "2026-12-29"
#undef MY_COPYRIGHT
#undef MY_VERSION_COPYRIGHT_DATE
#define MY_AUTHOR_NAME "Igor Pavlov"
#define MY_COPYRIGHT_PD "Igor Pavlov : Public domain"
#define MY_COPYRIGHT_CR "Copyright (c) 1999-2026 Igor Pavlov"

#ifdef USE_COPYRIGHT_CR
  #define MY_COPYRIGHT MY_COPYRIGHT_CR
#else
  #define MY_COPYRIGHT MY_COPYRIGHT_PD
#endif

#define MY_COPYRIGHT_DATE MY_COPYRIGHT " : " MY_DATE
#define MY_VERSION_COPYRIGHT_DATE MY_VERSION_CPU " : " MY_COPYRIGHT " : " MY_DATE
