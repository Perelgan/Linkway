package main

import (
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
	"unsafe"
)

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--restore-network" {
		if err := recoveryEntry(false, ""); err != nil {
			showError(err.Error())
			os.Exit(1)
		}
		return
	}
	if len(os.Args) == 3 && os.Args[1] == "--restore-network-elevated" {
		if err := recoveryEntry(true, os.Args[2]); err != nil {
			showError(err.Error())
			os.Exit(1)
		}
		return
	}
	if len(os.Args) == 3 && os.Args[1] == "--install-update" {
		installed, err := installUpdate(os.Args[2])
		if err != nil {
			message := "Не удалось установить обновление Linkway."
			if installed {
				message = "Обновление Linkway установлено. Откройте Linkway.exe вручную."
			}
			showError(message + "\n\n" + err.Error())
			os.Exit(1)
		}
		return
	}
	if err := startApplication(); err != nil {
		if askRecovery("Не удалось запустить Linkway.\n\n" + err.Error() + "\n\nВосстановить обычный интернет? VPN Linkway будет остановлен и блокировка снята.") {
			if recoveryErr := recoveryEntry(true, ""); recoveryErr != nil {
				showError(recoveryErr.Error())
			}
		}
		os.Exit(1)
	}
}

func startApplication() error {
	executable, err := os.Executable()
	if err != nil {
		return err
	}

	root := filepath.Dir(executable)
	unlock, err := lockInstallation(root)
	if err != nil {
		return err
	}
	defer unlock()
	if err := recoverUpdates(root); err != nil {
		return err
	}

	return launchApplication(root, os.Args[1:])
}

func launchApplication(root string, args []string) error {
	libraries := filepath.Join(root, "Libraries")
	app := filepath.Join(libraries, "Linkway.App.exe")
	if _, err := os.Stat(app); os.IsNotExist(err) {
		app = filepath.Join(libraries, "VPNDesktop.App.exe")
	}
	command := exec.Command(app, args...)
	command.Dir = libraries
	if err := command.Start(); err != nil {
		return err
	}
	// Pass the shell's foreground permission through to the UI process. On a
	// repeated launch it can then transfer that permission to the existing UI.
	syscall.NewLazyDLL("user32.dll").NewProc("AllowSetForegroundWindow").Call(uintptr(command.Process.Pid))
	return command.Process.Release()
}

func showError(message string) {
	messageBox := syscall.NewLazyDLL("user32.dll").NewProc("MessageBoxW")
	title, _ := syscall.UTF16PtrFromString("Linkway")
	body, _ := syscall.UTF16PtrFromString(message)
	messageBox.Call(0, uintptr(unsafe.Pointer(body)), uintptr(unsafe.Pointer(title)), 0x10)
}
