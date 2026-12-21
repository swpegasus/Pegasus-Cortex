Unicode true
RequestExecutionLevel admin
SilentInstall silent
!addplugindir /x86-unicode "${GUARD_DIR}"
OutFile "${FIXTURE_EXE}"

; This is a no-effect fixture. Only the guard may provide the test location.
Section
  ClearErrors
  PegasusBootstrap::Admit /NOUNLOAD
  IfErrors failed
  Pop $0
  IfErrors failed
  StrCmp $0 "C:\Program Files\PegasusHandoffFixture" 0 failed
  ClearErrors
  PegasusBootstrap::CurrentOuterPath /NOUNLOAD
  IfErrors failed
  Pop $1
  IfErrors failed
  StrCmp $1 "$0\PegasusCortexInstaller.exe" 0 failed
  FileOpen $2 "$0\fixture.txt" r
  IfErrors failed
  FileRead $2 $3
  FileClose $2
  StrCmp $3 "fixture-v1" 0 failed
  ClearErrors
  FileOpen $2 "$TEMP\guard.ready" w
  IfErrors failed
  FileWrite $2 "guard-admitted"
  FileClose $2
  StrCpy $4 0
waitObserver:
  IfFileExists "$TEMP\guard.release" done
  Sleep 100
  IntOp $4 $4 + 1
  IntCmp $4 450 failed waitObserver failed
done:
  SetErrorLevel 0
  Goto finish
failed:
  SetErrorLevel 8
finish:
SectionEnd
