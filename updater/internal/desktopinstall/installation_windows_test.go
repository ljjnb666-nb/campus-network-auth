package desktopinstall

import (
	"archive/zip"
	"os"
	"path/filepath"
	"testing"

	"chezhi.local/windowsupdater/velopackbundle"
)

func TestVerifiedStartupPinsRuntimeTree(t *testing.T) {
	const meta = `<package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd"><metadata><id>Fixture</id><version>1.0.3</version><mainExe>Fixture.exe</mainExe><os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>`
	root := t.TempDir()
	packagePath := filepath.Join(t.TempDir(), "full.nupkg")
	payload, err := os.Create(packagePath)
	if err != nil {
		t.Fatal(err)
	}
	archive := zip.NewWriter(payload)
	files := []struct{ archive, installed, data string }{
		{"Fixture.nuspec", "", meta},
		{"lib/app/sq.version", "current/sq.version", meta},
		{"lib/app/Fixture.exe", "current/Fixture.exe", "main"},
		{"lib/app/Fixture_ExecutionStub.exe", "Fixture.exe", "stub"},
		{"lib/app/Squirrel.exe", "Update.exe", "engine"},
		{"lib/app/deps/Native.dll", "current/deps/Native.dll", "sdk"},
	}
	for _, file := range files {
		entry, err := archive.Create(file.archive)
		if err != nil {
			t.Fatal(err)
		}
		if _, err := entry.Write([]byte(file.data)); err != nil {
			t.Fatal(err)
		}
		if file.installed == "" {
			continue
		}
		path := filepath.Join(root, filepath.FromSlash(file.installed))
		if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, []byte(file.data), 0600); err != nil {
			t.Fatal(err)
		}
	}
	if err := archive.Close(); err != nil {
		t.Fatal(err)
	}
	if err := payload.Close(); err != nil {
		t.Fatal(err)
	}
	install := &Installation{root: root}
	identity := velopackbundle.Identity{ID: "Fixture", Version: "1.0.3", MainExe: "Fixture.exe"}
	_, guard, release, err := install.OpenVerifiedProgram(packagePath, identity)
	if err != nil {
		t.Fatal(err)
	}
	sdk := filepath.Join(root, "current", "deps", "Native.dll")
	writeErr := os.WriteFile(sdk, []byte("new"), 0600)
	renameErr := os.Rename(filepath.Dir(sdk), filepath.Join(root, "renamed"))
	if err := os.WriteFile(filepath.Join(root, "current", "unexpected.fixture"), []byte("fixture"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := guard(); err == nil {
		t.Fatal("new startup member was not detected")
	}
	release()
	if err := os.Remove(filepath.Join(root, "current", "unexpected.fixture")); err != nil {
		t.Fatal(err)
	}
	if writeErr == nil || renameErr == nil {
		t.Fatal("runtime file or directory was mutable while pinned")
	}
	if err := os.WriteFile(sdk, []byte("new"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, _, release, err := install.OpenVerifiedProgram(packagePath, identity); err == nil {
		release()
		t.Fatal("changed dependency passed startup verification")
	}
}
