package main

import (
	"os"
	"path/filepath"
	"testing"
)

func TestHistoricalPackageCanBeInstalledAfterRename(t *testing.T) {
	root, stage, payload := fixtureTrees(t)
	oldPayload := filepath.Join(stage, "package", "VPNDesktop")
	if err := os.Rename(payload, oldPayload); err != nil {
		t.Fatal(err)
	}
	for _, pair := range [][2]string{{"Linkway.exe", "VPNDesktop.exe"}, {"Libraries/Linkway.dll", "Libraries/VPNDesktop.dll"}, {"Libraries/Linkway.App.exe", "Libraries/VPNDesktop.App.exe"}} {
		if err := os.Rename(filepath.Join(oldPayload, pair[0]), filepath.Join(oldPayload, pair[1])); err != nil {
			t.Fatal(err)
		}
	}
	writeFixture(t, root, "Cores/selected.json", "preserve core selection")
	if err := installFiles(root, stage); err != nil {
		t.Fatal(err)
	}
	if readFixture(t, root, "Libraries/VPNDesktop.dll") != "same Libraries\\Linkway.dll" {
		t.Fatal("legacy DLL missing")
	}
	if _, err := os.Stat(filepath.Join(root, "Libraries/Linkway.dll")); !os.IsNotExist(err) {
		t.Fatal("obsolete canonical DLL was not removed")
	}
	if readFixture(t, root, "Cores/selected.json") != "preserve core selection" {
		t.Fatal("user data changed")
	}
	if launcherName != "Linkway.exe" {
		t.Fatal("transaction layout leaked")
	}
}

func TestCanonicalUpdatePreservesLegacyShortcutForwarder(t *testing.T) {
	root, stage, payload := fixtureTrees(t)
	writeFixture(t, root, "VPNDesktop.exe", "legacy forwarder")
	writeFixture(t, root, "Libraries/VPNDesktop.dll", "legacy DLL")
	writeFixture(t, payload, fixtureDll, "updated canonical DLL")
	if err := installFiles(root, stage); err != nil {
		t.Fatal(err)
	}
	if readFixture(t, root, "VPNDesktop.exe") != "legacy forwarder" {
		t.Fatal("custom shortcuts broken")
	}
	if readFixture(t, root, fixtureDll) != "updated canonical DLL" {
		t.Fatal("canonical app was not updated")
	}
	if _, err := os.Stat(filepath.Join(root, "Libraries/VPNDesktop.dll")); !os.IsNotExist(err) {
		t.Fatal("obsolete alias was not cleaned")
	}
}
