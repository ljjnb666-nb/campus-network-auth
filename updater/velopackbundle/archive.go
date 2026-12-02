package velopackbundle

import (
	"archive/zip"
	"bytes"
	"encoding/xml"
	"errors"
	"io"
	"io/fs"
	"regexp"
	"strings"
)

type Identity struct {
	ID      string
	Version string
	MainExe string
}

var windowsComponent = regexp.MustCompile(`^[a-zA-Z0-9_.()\[\] -]+$`)
var deviceName = regexp.MustCompile(`^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$`)

func safePath(name string) bool {
	if !fs.ValidPath(name) {
		return false
	}
	for _, part := range strings.Split(name, "/") {
		if !windowsComponent.MatchString(part) || strings.TrimRight(part, " .") != part {
			return false
		}
		base, _, _ := strings.Cut(part, ".")
		if deviceName.MatchString(strings.ToUpper(strings.TrimRight(base, " "))) {
			return false
		}
	}
	return true
}

func manifest(f *zip.File, want Identity) ([]byte, error) {
	if f == nil || f.UncompressedSize64 > 32<<10 {
		return nil, errors.New("missing or oversized Velopack manifest")
	}
	r, err := f.Open()
	if err != nil {
		return nil, err
	}
	raw, err := io.ReadAll(io.LimitReader(r, (32<<10)+1))
	_ = r.Close()
	if err != nil || len(raw) > 32<<10 {
		return nil, errors.New("could not read Velopack manifest")
	}
	var parsed struct {
		XMLName  xml.Name `xml:"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd package"`
		Metadata []struct {
			ID      []string `xml:"id"`
			Version []string `xml:"version"`
			MainExe []string `xml:"mainExe"`
			OS      []string `xml:"os"`
			Machine []string `xml:"machineArchitecture"`
		} `xml:"metadata"`
	}
	if err := xml.Unmarshal(raw, &parsed); err != nil || len(parsed.Metadata) != 1 {
		return nil, errors.New("invalid Velopack manifest")
	}
	m := parsed.Metadata[0]
	equals := func(values []string, value string) bool { return len(values) == 1 && values[0] == value }
	if !equals(m.ID, want.ID) || !equals(m.Version, want.Version) || !equals(m.MainExe, want.MainExe) ||
		!equals(m.OS, "win") || !equals(m.Machine, "x64") {
		return nil, errors.New("Velopack product, version, executable or target mismatch")
	}
	return raw, nil
}

// ValidateArchive checks names and the two manifests from which Velopack
// derives installation and startup identity. src must be an authenticated,
// immutable full package.
func ValidateArchive(src io.ReaderAt, size int64, want Identity) error {
	_, err := ArchiveExpandedSize(src, size, want)
	return err
}

// ArchiveExpandedSize measures only a structurally validated archive.
func ArchiveExpandedSize(src io.ReaderAt, size int64, want Identity) (uint64, error) {
	if want.ID == "" || want.MainExe == "" || !safePath(want.ID) || !safePath(want.MainExe) ||
		strings.Contains(want.ID+want.MainExe, "/") || !strings.HasSuffix(want.MainExe, ".exe") {
		return 0, errors.New("invalid expected Velopack identity")
	}
	z, err := zip.NewReader(src, size)
	if err != nil || len(z.File) > 4096 {
		return 0, errors.New("invalid Velopack archive")
	}
	index := make(map[string]*zip.File, len(z.File))
	var expanded uint64
	for _, f := range z.File {
		const maxExpanded = 1 << 30
		name := f.Name
		key := strings.ToLower(name)
		if !safePath(name) || !f.Mode().IsRegular() || f.Flags&1 != 0 ||
			(f.Method != zip.Deflate && f.Method != zip.Store) || f.UncompressedSize64 > maxExpanded-expanded {
			return 0, errors.New("unsafe Velopack archive entry")
		}
		if name != "[Content_Types].xml" && name != "_rels/.rels" && name != want.ID+".nuspec" &&
			!strings.HasPrefix(name, "lib/app/") {
			return 0, errors.New("unexpected Velopack archive entry")
		}
		if index[key] != nil {
			return 0, errors.New("duplicate Velopack archive entry")
		}
		index[key] = f
		expanded += f.UncompressedSize64
	}
	for key := range index {
		for i := strings.LastIndexByte(key, '/'); i >= 0; i = strings.LastIndexByte(key, '/') {
			parent := key[:i]
			if index[parent] != nil {
				return 0, errors.New("Velopack archive path overlaps a file")
			}
			key = parent
		}
	}
	exe := index[strings.ToLower("lib/app/"+want.MainExe)]
	if exe == nil || exe.Name != "lib/app/"+want.MainExe {
		return 0, errors.New("missing Velopack main executable")
	}
	nuspec, err := manifest(index[strings.ToLower(want.ID+".nuspec")], want)
	if err != nil {
		return 0, err
	}
	versionFile := index["lib/app/sq.version"]
	if versionFile == nil || versionFile.Name != "lib/app/sq.version" {
		return 0, errors.New("missing Velopack version manifest")
	}
	version, err := manifest(versionFile, want)
	if err != nil {
		return 0, err
	}
	if !bytes.Equal(nuspec, version) {
		return 0, errors.New("Velopack manifests differ")
	}
	return expanded, nil
}
