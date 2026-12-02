package velopackbundle

import (
	"archive/zip"
	"bytes"
	"os"
	"strings"
	"testing"
)

func TestArchiveIdentityAndWindowsPathConflicts(t *testing.T) {
	const manifestText = `<package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
<metadata><id>Example</id><version>1.2.3</version><mainExe>Example.exe</mainExe>
<os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>`
	want := Identity{ID: "Example", Version: "1.2.3", MainExe: "Example.exe"}
	for _, test := range []struct {
		name, extra, installedManifest string
		link, reject                   bool
	}{
		{name: "valid"},
		{name: "wrong version", installedManifest: strings.Replace(manifestText, "1.2.3", "1.2.2", 1), reject: true},
		{name: "duplicate identity", installedManifest: strings.Replace(manifestText, "<id>Example</id>", "<id>Example</id><id>Example</id>", 1), reject: true},
		{name: "drive stream", extra: "lib/app/data:stream", reject: true},
		{name: "dot dot", extra: "lib/app/../data", reject: true},
		{name: "reserved device", extra: "lib/app/AUX.log", reject: true},
		{name: "trailing dot", extra: "lib/app/data.", reject: true},
		{name: "case collision", extra: "lib/app/example.EXE", reject: true},
		{name: "file directory overlap", extra: "lib/app/Example.exe/child", reject: true},
		{name: "symbolic link", extra: "lib/app/settings", link: true, reject: true},
	} {
		t.Run(test.name, func(t *testing.T) {
			var buf bytes.Buffer
			z := zip.NewWriter(&buf)
			add := func(name, body string, mode os.FileMode) {
				h := &zip.FileHeader{Name: name, Method: zip.Store}
				h.SetMode(mode)
				w, err := z.CreateHeader(h)
				if err != nil {
					t.Fatal(err)
				}
				if _, err := w.Write([]byte(body)); err != nil {
					t.Fatal(err)
				}
			}
			installed := test.installedManifest
			if installed == "" {
				installed = manifestText
			}
			add("Example.nuspec", manifestText, 0600)
			add("lib/app/sq.version", installed, 0600)
			add("lib/app/Example.exe", "", 0600)
			if test.extra != "" {
				mode := os.FileMode(0600)
				if test.link {
					mode |= os.ModeSymlink
				}
				add(test.extra, "", mode)
			}
			if err := z.Close(); err != nil {
				t.Fatal(err)
			}
			err := ValidateArchive(bytes.NewReader(buf.Bytes()), int64(buf.Len()), want)
			if (err != nil) != test.reject {
				t.Fatalf("expected rejection %v, got %v", test.reject, err)
			}
		})
	}
}
