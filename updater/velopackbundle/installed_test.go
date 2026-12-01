package velopackbundle

import (
	"archive/zip"
	"bytes"
	"io/fs"
	"testing"
	"testing/fstest"
)

func TestRollbackPackageMustMatchWholeInstalledBuild(t *testing.T) {
	const metadata = `<package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
<metadata><id>Example</id><version>1.2.3</version><mainExe>Example.exe</mainExe>
<os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>`
	var bundle bytes.Buffer
	writer := zip.NewWriter(&bundle)
	for name, data := range map[string]string{
		"Example.nuspec":                    metadata,
		"lib/app/sq.version":                metadata,
		"lib/app/Example.exe":               "app",
		"lib/app/Example_ExecutionStub.exe": "stub",
		"lib/app/Squirrel.exe":              "updater",
		"lib/app/deps/Native.dll":           "native",
	} {
		w, err := writer.Create(name)
		if err != nil {
			t.Fatal(err)
		}
		if _, err := w.Write([]byte(data)); err != nil {
			t.Fatal(err)
		}
	}
	if err := writer.Close(); err != nil {
		t.Fatal(err)
	}
	for _, tc := range []struct {
		name   string
		edit   func(fstest.MapFS)
		reject bool
	}{
		{name: "exact"},
		{name: "replaced native file", edit: func(installed fstest.MapFS) {
			installed["current/deps/Native.dll"].Data = []byte("amends")
		}, reject: true},
		{name: "missing native file", edit: func(installed fstest.MapFS) {
			delete(installed, "current/deps/Native.dll")
		}, reject: true},
		{name: "unexpected runtime file", edit: func(installed fstest.MapFS) {
			installed["current/extra.dll"] = &fstest.MapFile{Data: []byte("unexpected")}
		}, reject: true},
		{name: "linked application", edit: func(installed fstest.MapFS) {
			installed["current/Example.exe"].Mode = fs.ModeSymlink
		}, reject: true},
		{name: "different updater", edit: func(installed fstest.MapFS) {
			installed["Update.exe"].Data = []byte("replace")
		}, reject: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			installed := fstest.MapFS{
				"Update.exe":              {Data: []byte("updater")},
				"Example.exe":             {Data: []byte("stub")},
				"current/Example.exe":     {Data: []byte("app")},
				"current/sq.version":      {Data: []byte(metadata)},
				"current/deps/Native.dll": {Data: []byte("native")},
			}
			if tc.edit != nil {
				tc.edit(installed)
			}
			err := VerifyInstalled(bytes.NewReader(bundle.Bytes()), int64(bundle.Len()), Identity{"Example", "1.2.3", "Example.exe"}, installed)
			if (err != nil) != tc.reject {
				t.Fatalf("expected rejection %v got %v", tc.reject, err)
			}
		})
	}
}
