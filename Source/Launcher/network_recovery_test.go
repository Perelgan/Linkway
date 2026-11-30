package main

import (
	"os/user"
	"path/filepath"
	"syscall"
	"testing"
)

func TestRecoveryChecksCurrentProcessOwner(t *testing.T) {
	account, err := user.Current()
	if err != nil {
		t.Fatal(err)
	}
	process, err := syscall.GetCurrentProcess()
	if err != nil {
		t.Fatal(err)
	}
	if own, err := recoveryOwnsProcess(process, account.Uid); err != nil || !own {
		t.Fatalf("current process ownership failed: %v", err)
	}
	if own, err := recoveryOwnsProcess(process, "S-1-5-21-NOT-THE-OWNER"); err != nil || own {
		t.Fatalf("foreign identity accepted: %v", err)
	}
}

func TestRecoveryTargetsOnlyOwnSessionAndInstallation(t *testing.T) {
	root := `C:\Linkway`
	local := `C:\Users\Fixture\AppData\Local`
	program := `C:\Program Files`
	sid := "S-1-5-21-1234"
	prefix := "Linkway.Session.v1." + sid + ".3-"
	name := prefix + "0123456789abcdef0123456789abcdef"
	cases := []struct {
		path    string
		allowed bool
	}{
		{filepath.Join(root, "Libraries", "VPNDesktop.App.exe"), true},
		{filepath.Join(local, "VPNDesktop", name, "Linkway.Session.exe"), true},
		{filepath.Join(program, name, "Linkway.Session.exe"), true},
		{filepath.Join(program, name, "Linkway.UpdateGuard.exe"), true},
		{filepath.Join(local, "VPNDesktop", "Linkway.Session.v1.S-1-5-21-OTHER.3-0123456789abcdef0123456789abcdef", "Linkway.Session.exe"), false},
		{filepath.Join(local, "VPNDesktop", "Linkway.Session.v1."+sid+".4-0123456789abcdef0123456789abcdef", "Linkway.Session.exe"), false},
		{filepath.Join(local, "VPNDesktop", prefix+"not-a-guid", "Linkway.Session.exe"), false},
		{filepath.Join(root, "Libraries", "mihomo.exe"), false},
		{filepath.Join(root, "OtherVPN", "sing-box.exe"), false},
		{filepath.Join(`C:\OtherLinkway`, "Libraries", "VPNDesktop.App.exe"), false},
	}
	for _, item := range cases {
		if got := recoveryProcessPath(item.path, root, local, program, sid, 3); got != item.allowed {
			t.Fatalf("recoveryProcessPath(%q) = %v, want %v", item.path, got, item.allowed)
		}
	}
}

func TestRecoveryRejectsInvalidProxyJournal(t *testing.T) {
	good := recoveryProxyJournal{Before: recoveryProxySettings{Flags: 9}, Applied: recoveryProxySettings{Flags: 3, Server: "127.0.0.1:23456"}}
	if !validRecoveryProxyJournal(good) {
		t.Fatal("normal Linkway proxy journal rejected")
	}
	for _, server := range []string{"192.168.1.1:8080", "example.com:8080", "127.0.0.1:0", "127.0.0.1:65536", "127.0.0.1:invalid"} {
		bad := good
		bad.Applied.Server = server
		if validRecoveryProxyJournal(bad) {
			t.Fatalf("unsafe proxy journal accepted: %s", server)
		}
	}
	bad := good
	bad.Before.Flags = -1
	if validRecoveryProxyJournal(bad) {
		t.Fatal("invalid flags accepted")
	}
}
