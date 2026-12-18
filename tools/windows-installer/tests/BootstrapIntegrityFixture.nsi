; REVIEW FIXTURE ONLY. It has no installation, trust, registry or service steps.
; Run only in an owned, already-protected native stage with an independent
; medium-token observer; the pause permits inspection before the plugin call.
Unicode true
RequestExecutionLevel admin
SilentInstall silent
!ifndef BOOTSTRAP_FIXTURE_OUTPUT
  !error "BOOTSTRAP_FIXTURE_OUTPUT is required"
!endif
OutFile "${BOOTSTRAP_FIXTURE_OUTPUT}"

Section
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  File /oname=System.dll "${NSISDIR}\Plugins\x86-unicode\System.dll"
  IfErrors fixture_error
  ; Publish only after the test copy is completely extracted and closed.
  ClearErrors
  FileOpen $0 "$TEMP\bootstrap-fixture-plugin-path.txt" w
  IfErrors fixture_error
  FileWrite $0 "$PLUGINSDIR"
  FileClose $0
  ; The host releases this barrier only after the separate medium observer has
  ; completed. An absent release fails rather than silently observing too late.
  StrCpy $1 0
fixture_wait_release:
  IfFileExists "$TEMP\bootstrap-fixture-release.txt" fixture_release
  Sleep 100
  IntOp $1 $1 + 1
  IntCmp $1 900 fixture_error fixture_wait_release fixture_error
fixture_release:
  ; Keep the actual plugin load live long enough for the owned test host to
  ; inspect the debugger's load-event file handle and for the separate medium
  ; observer to make read-only label and access checks.
  System::Call 'kernel32::Sleep(i 30000)'
  SetErrorLevel 0
  Goto fixture_end
fixture_error:
  SetErrorLevel 8
fixture_end:
SectionEnd
