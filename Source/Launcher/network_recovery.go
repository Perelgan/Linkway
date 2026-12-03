package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/user"
	"path/filepath"
	"regexp"
	"runtime"
	"strconv"
	"strings"
	"syscall"
	"unsafe"
)

// Recovery stays in the native launcher so a damaged Libraries directory cannot
// prevent the user from explicitly restoring ordinary Internet access.
func recoveryEntry(confirmed bool, expectedSID string) error {
	account, err := user.Current()
	if err != nil {
		return err
	}
	if expectedSID != "" && account.Uid != expectedSID {
		return errors.New("Восстановление нужно запускать от имени той же учётной записи Windows.")
	}
	if !confirmed && !askRecovery("Восстановить обычный доступ к интернету?\n\nVPN Linkway будет остановлен, блокировка снята и сохранённые настройки прокси восстановлены. Трафик сможет идти напрямую.") {
		return nil
	}
	executable, err := os.Executable()
	if err != nil {
		return err
	}
	if !recoveryElevated() {
		verb, _ := syscall.UTF16PtrFromString("runas")
		file, _ := syscall.UTF16PtrFromString(executable)
		args, _ := syscall.UTF16PtrFromString("--restore-network-elevated " + account.Uid)
		code, _, callErr := syscall.NewLazyDLL("shell32.dll").NewProc("ShellExecuteW").Call(0,
			uintptr(unsafe.Pointer(verb)), uintptr(unsafe.Pointer(file)), uintptr(unsafe.Pointer(args)), 0, 1)
		if code <= 32 {
			return fmt.Errorf("Не удалось получить права для восстановления сети: %v", callErr)
		}
		return nil
	}
	root := filepath.Dir(executable)
	unlock, err := lockInstallation(root)
	if err != nil {
		return err
	}
	defer unlock()
	if err := stopRecoveryProcesses(root, account.Uid); err != nil {
		return err
	}
	if err := restoreRecoveryProxy(filepath.Join(os.Getenv("LOCALAPPDATA"), "VPNDesktop", "proxy-restore.json")); err != nil {
		return err
	}
	if err := recoverUpdates(root); err != nil {
		return fmt.Errorf("Сеть восстановлена, но восстановить файлы Linkway не удалось: %w", err)
	}
	showRecoveryInfo("Сеть восстановлена. VPN Linkway остановлен, обычный интернет разрешён. Можно повторить установку приложения.")
	return nil
}

func recoveryElevated() bool {
	var token syscall.Token
	process, err := syscall.GetCurrentProcess()
	if err != nil || syscall.OpenProcessToken(process, syscall.TOKEN_QUERY, &token) != nil {
		return false
	}
	defer token.Close()
	var elevation, size uint32
	ok, _, _ := syscall.NewLazyDLL("advapi32.dll").NewProc("GetTokenInformation").Call(uintptr(token), 20,
		uintptr(unsafe.Pointer(&elevation)), 4, uintptr(unsafe.Pointer(&size)))
	return ok != 0 && elevation != 0
}

func askRecovery(message string) bool { return recoveryMessage(message, 0x34) == 6 }
func showRecoveryInfo(message string) { recoveryMessage(message, 0x40) }
func recoveryMessage(message string, flags uintptr) uintptr {
	title, _ := syscall.UTF16PtrFromString("Linkway — восстановление сети")
	text, _ := syscall.UTF16PtrFromString(message)
	result, _, _ := syscall.NewLazyDLL("user32.dll").NewProc("MessageBoxW").Call(0,
		uintptr(unsafe.Pointer(text)), uintptr(unsafe.Pointer(title)), flags)
	return result
}

func recoveryProcessPath(path, root, localData, programFiles, sid string, session uint32) bool {
	if strings.EqualFold(filepath.Clean(path), filepath.Join(root, "Libraries", "Linkway.App.exe")) ||
		strings.EqualFold(filepath.Clean(path), filepath.Join(root, "Libraries", "VPNDesktop.App.exe")) {
		return true
	}
	if !strings.EqualFold(filepath.Base(path), "Linkway.Session.exe") && !strings.EqualFold(filepath.Base(path), "Linkway.UpdateGuard.exe") {
		return false
	}
	directory := filepath.Dir(path)
	parent := filepath.Dir(directory)
	if !strings.EqualFold(parent, filepath.Join(localData, "VPNDesktop")) && !strings.EqualFold(parent, programFiles) {
		return false
	}
	prefix := fmt.Sprintf("Linkway.Session.v1.%s.%d-", sid, session)
	folder := filepath.Base(directory)
	return strings.HasPrefix(folder, prefix) && regexp.MustCompile(`^[0-9a-f]{32}$`).MatchString(strings.TrimPrefix(folder, prefix))
}

func recoverySession(pid uint32) (uint32, error) {
	var session uint32
	ok, _, err := syscall.NewLazyDLL("kernel32.dll").NewProc("ProcessIdToSessionId").Call(uintptr(pid), uintptr(unsafe.Pointer(&session)))
	if ok == 0 {
		return 0, err
	}
	return session, nil
}

func stopRecoveryProcesses(root, sid string) error {
	// A second pass catches a host that the GUI was already starting when stopped.
	for pass := 0; pass < 2; pass++ {
		if err := stopRecoveryProcessPass(root, sid); err != nil {
			return err
		}
	}
	return nil
}

func stopRecoveryProcessPass(root, sid string) error {
	session, err := recoverySession(uint32(os.Getpid()))
	if err != nil {
		return err
	}
	snapshot, err := syscall.CreateToolhelp32Snapshot(syscall.TH32CS_SNAPPROCESS, 0)
	if err != nil {
		return err
	}
	defer syscall.CloseHandle(snapshot)
	var entry syscall.ProcessEntry32
	entry.Size = uint32(unsafe.Sizeof(entry))
	var hosts, interfaces, guards []syscall.Handle
	defer func() {
		for _, handle := range append(append(hosts, interfaces...), guards...) {
			syscall.CloseHandle(handle)
		}
	}()
	next := syscall.Process32First(snapshot, &entry)
	if next != nil {
		return next
	}
	for ; next == nil; next = syscall.Process32Next(snapshot, &entry) {
		name := syscall.UTF16ToString(entry.ExeFile[:])
		if !strings.EqualFold(name, "Linkway.Session.exe") && !strings.EqualFold(name, "Linkway.App.exe") && !strings.EqualFold(name, "VPNDesktop.App.exe") && !strings.EqualFold(name, "Linkway.UpdateGuard.exe") {
			continue
		}
		processSession, err := recoverySession(entry.ProcessID)
		if err != nil || processSession != session {
			continue
		}
		handle, err := syscall.OpenProcess(0x1000|0x0001|syscall.SYNCHRONIZE, false, entry.ProcessID)
		if err != nil {
			if errors.Is(err, syscall.Errno(87)) {
				continue
			}
			return errors.New("Не удалось открыть процесс Linkway. Запустите восстановление от имени администратора.")
		}
		owned, err := recoveryOwnsProcess(handle, sid)
		if err != nil {
			syscall.CloseHandle(handle)
			return errors.New("Не удалось проверить владельца процесса Linkway.")
		}
		if !owned {
			syscall.CloseHandle(handle)
			continue
		}
		path := make([]uint16, 32768)
		size := uint32(len(path))
		ok, _, _ := syscall.NewLazyDLL("kernel32.dll").NewProc("QueryFullProcessImageNameW").Call(uintptr(handle), 0,
			uintptr(unsafe.Pointer(&path[0])), uintptr(unsafe.Pointer(&size)))
		if ok == 0 {
			state, _ := syscall.WaitForSingleObject(handle, 0)
			syscall.CloseHandle(handle)
			if state == syscall.WAIT_OBJECT_0 {
				continue
			}
			return errors.New("Не удалось проверить путь процесса Linkway.")
		}
		image := syscall.UTF16ToString(path[:size])
		if !recoveryProcessPath(image, root, os.Getenv("LOCALAPPDATA"), os.Getenv("ProgramFiles"), sid, session) {
			syscall.CloseHandle(handle)
			continue
		}
		if strings.EqualFold(name, "Linkway.Session.exe") {
			hosts = append(hosts, handle)
		} else if strings.EqualFold(name, "Linkway.UpdateGuard.exe") {
			guards = append(guards, handle)
		} else {
			interfaces = append(interfaces, handle)
		}
	}
	if !errors.Is(next, syscall.ERROR_NO_MORE_FILES) {
		return next
	}
	// The host owns the core job and its WFP filters; the GUI may own the temporary
	// update guard. Stop only validated processes, without touching other VPNs.
	for _, handle := range append(append(interfaces, hosts...), guards...) {
		if state, _ := syscall.WaitForSingleObject(handle, 0); state == syscall.WAIT_OBJECT_0 {
			continue
		}
		if err := syscall.TerminateProcess(handle, 0); err != nil {
			return err
		}
		state, err := syscall.WaitForSingleObject(handle, 10000)
		if err != nil || state != syscall.WAIT_OBJECT_0 {
			return errors.New("Процесс Linkway не завершился. Перезапустите Windows перед повторной попыткой.")
		}
	}
	return nil
}

func recoveryOwnsProcess(handle syscall.Handle, sid string) (bool, error) {
	var token syscall.Token
	if err := syscall.OpenProcessToken(handle, syscall.TOKEN_QUERY, &token); err != nil {
		return false, err
	}
	defer token.Close()
	owner, err := token.GetTokenUser()
	if err != nil {
		return false, err
	}
	value, err := owner.User.Sid.String()
	return value == sid, err
}

type recoveryProxySettings struct {
	Flags                      int
	Server, Bypass, AutoConfig string
}
type recoveryProxyJournal struct{ Before, Applied recoveryProxySettings }
type recoveryProxyOption struct {
	Key   uint32
	Value uintptr
}
type recoveryProxyList struct {
	Size         uint32
	Connection   uintptr
	Count, Error uint32
	Options      uintptr
}

func restoreRecoveryProxy(path string) error {
	input, err := os.Open(path)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	defer input.Close()
	if info, err := input.Stat(); err != nil || info.Size() > 65536 {
		return errors.New("Недопустимый размер журнала прокси Linkway.")
	}
	var journal recoveryProxyJournal
	if err := json.NewDecoder(io.LimitReader(input, 65537)).Decode(&journal); err != nil {
		return errors.New("Не удалось прочитать сохранённые настройки прокси Linkway. Проверьте раздел «Прокси» в параметрах Windows.")
	}
	if !validRecoveryProxyJournal(journal) {
		return errors.New("Недопустимый журнал восстановления прокси Linkway.")
	}
	current, err := readRecoveryProxy()
	if err != nil {
		return err
	}
	if current.Server == journal.Applied.Server && current.Flags&2 != 0 {
		if err := writeRecoveryProxy(journal.Before); err != nil {
			return err
		}
	}
	input.Close()
	return os.Remove(path)
}

func validRecoveryProxyJournal(journal recoveryProxyJournal) bool {
	if journal.Before.Flags < 0 || journal.Before.Flags > 31 {
		return false
	}
	value := strings.TrimPrefix(journal.Applied.Server, "127.0.0.1:")
	if value == journal.Applied.Server {
		return false
	}
	port, err := strconv.Atoi(value)
	return err == nil && port > 0 && port <= 65535 && journal.Applied.Flags&2 != 0
}

func readRecoveryProxy() (recoveryProxySettings, error) {
	options := []recoveryProxyOption{{Key: 10}, {Key: 2}, {Key: 3}, {Key: 4}}
	list := recoveryProxyList{Count: 4, Options: uintptr(unsafe.Pointer(&options[0]))}
	list.Size = uint32(unsafe.Sizeof(list))
	var pin runtime.Pinner
	pin.Pin(&options[0])
	pin.Pin(&list)
	defer pin.Unpin()
	size := list.Size
	ok, _, err := syscall.NewLazyDLL("wininet.dll").NewProc("InternetQueryOptionW").Call(0, 75,
		uintptr(unsafe.Pointer(&list)), uintptr(unsafe.Pointer(&size)))
	if ok == 0 {
		return recoveryProxySettings{}, err
	}
	defer func() {
		for _, option := range options[1:] {
			if option.Value != 0 {
				syscall.NewLazyDLL("kernel32.dll").NewProc("GlobalFree").Call(option.Value)
			}
		}
	}()
	text := func(index int) string {
		if options[index].Value == 0 {
			return ""
		}
		return syscall.UTF16ToString((*[32768]uint16)(unsafe.Pointer(options[index].Value))[:])
	}
	return recoveryProxySettings{int(options[0].Value), text(1), text(2), text(3)}, nil
}

func writeRecoveryProxy(settings recoveryProxySettings) error {
	server, err := syscall.UTF16PtrFromString(settings.Server)
	if err != nil {
		return err
	}
	bypass, err := syscall.UTF16PtrFromString(settings.Bypass)
	if err != nil {
		return err
	}
	auto, err := syscall.UTF16PtrFromString(settings.AutoConfig)
	if err != nil {
		return err
	}
	options := []recoveryProxyOption{{1, uintptr(settings.Flags)}, {2, uintptr(unsafe.Pointer(server))},
		{3, uintptr(unsafe.Pointer(bypass))}, {4, uintptr(unsafe.Pointer(auto))}}
	list := recoveryProxyList{Count: 4, Options: uintptr(unsafe.Pointer(&options[0]))}
	list.Size = uint32(unsafe.Sizeof(list))
	var pin runtime.Pinner
	pin.Pin(server)
	pin.Pin(bypass)
	pin.Pin(auto)
	pin.Pin(&options[0])
	pin.Pin(&list)
	defer pin.Unpin()
	wininet := syscall.NewLazyDLL("wininet.dll")
	ok, _, callErr := wininet.NewProc("InternetSetOptionW").Call(0, 75, uintptr(unsafe.Pointer(&list)), uintptr(list.Size))
	if ok == 0 {
		return callErr
	}
	wininet.NewProc("InternetSetOptionW").Call(0, 39, 0, 0)
	wininet.NewProc("InternetSetOptionW").Call(0, 37, 0, 0)
	return nil
}
