7Rar 1.0.0
==========

7Rar is a file archiver for 64-bit Windows 10 (2004 or later) and Windows 11.
It is based on 7-Zip 26.07, Copyright (C) 1999-2026 Igor Pavlov.

Creates:   7z, ZIP, TAR, GZ, BZ2, XZ, WIM
Extracts:  the same formats and RAR, CAB, ISO, ARJ, LZH, ZST, DEB, RPM, VHD and others
RAR archives can be opened, tested and extracted, but not created or changed.


Command line
------------

7z.exe has all commands of 7-Zip and these new ones:

  7z rr  archive.7z -n10        add a recovery record of 10 % (7z and ZIP, default 5 %)
  7z rr- archive.7z             remove the recovery record
  7z ri  archive.7z             show information about the recovery record
  7z rv  archive.7z.001 -n2     create 2 recovery volumes for archive.7z.001, .002, ...
  7z rc  archive.7z             rebuild a damaged archive or missing volumes

  7z a archive.zip files -mgpu=on     compress to ZIP with the graphics card


Recovery data
-------------

A recovery record is a part of the archive, and recovery volumes are separate files.
Both can restore damaged data up to their size. Without them, damaged parts of an
archive cannot be restored: "Repair" then saves only the files that are still good.


Secure deletion
---------------

The option to overwrite temporary files is reliable only on hard disks. An SSD can keep
old copies of data. Use full disk encryption, such as BitLocker, if that is important.


License
-------

GNU LGPL and the unRAR restriction. See License.txt.
The unRAR code may not be used to develop a RAR (WinRAR) compatible archiver.
