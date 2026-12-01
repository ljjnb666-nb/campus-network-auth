// Package velopackbundle reads the embedded full package from a Velopack
// 1.2.161 Windows Setup image without executing the installer.
package velopackbundle

import (
	"bytes"
	"debug/pe"
	"encoding/binary"
	"errors"
	"io"
)

// The marker and two preceding 64-bit fields are the on-disk contract of
// https://github.com/velopack/velopack/blob/1.2.161/src/bins/src/setup.rs
var marker = []byte{
	0x94, 0xf0, 0xb1, 0x7b, 0x68, 0x93, 0xe0, 0x29,
	0x37, 0xeb, 0x34, 0xef, 0x53, 0xaa, 0xe7, 0xd4,
	0x2b, 0x54, 0xf5, 0x70, 0x7e, 0xf5, 0xd6, 0xf5,
	0x78, 0x54, 0x98, 0x3e, 0x5e, 0x94, 0xed, 0x7d,
}

// Payload returns a read-only view of the ZIP bytes. A production caller
// must authenticate the complete Setup image and hold its original Windows
// file handle open for the lifetime of the returned reader.
func Payload(src io.ReaderAt, size int64) (*io.SectionReader, error) {
	if size <= 0 {
		return nil, errors.New("empty Velopack Setup image")
	}
	image := io.NewSectionReader(src, 0, size)
	f, err := pe.NewFile(image)
	if err != nil || f.Machine != pe.IMAGE_FILE_MACHINE_AMD64 {
		return nil, errors.New("invalid x64 Velopack Setup image")
	}
	defer f.Close()
	h, ok := f.OptionalHeader.(*pe.OptionalHeader64)
	if !ok {
		return nil, errors.New("invalid Velopack Setup header")
	}
	data := f.Section(".rdata")
	if data == nil || data.Size > 16<<20 {
		return nil, errors.New("invalid Velopack Setup read-only section")
	}
	header, err := data.Data()
	if err != nil {
		return nil, err
	}
	m := bytes.Index(header, marker)
	if m < 16 || bytes.Count(header, marker) != 1 {
		return nil, errors.New("missing or ambiguous Velopack bundle marker")
	}
	start := binary.LittleEndian.Uint64(header[m-16 : m-8])
	length := binary.LittleEndian.Uint64(header[m-8 : m])
	imageEnd := uint64(h.SizeOfHeaders)
	for _, s := range f.Sections {
		end := uint64(s.Offset) + uint64(s.Size)
		if end > imageEnd {
			imageEnd = end
		}
	}
	bodyEnd := uint64(size)
	const securityDirectory = 4 // PE certificate table uses a file offset.
	if h.NumberOfRvaAndSizes > securityDirectory {
		cert := h.DataDirectory[securityDirectory]
		if cert.VirtualAddress != 0 || cert.Size != 0 {
			if cert.VirtualAddress == 0 || cert.VirtualAddress%8 != 0 || cert.Size < 8 ||
				uint64(cert.VirtualAddress)+uint64(cert.Size) != bodyEnd {
				return nil, errors.New("invalid Setup certificate boundary")
			}
			bodyEnd = uint64(cert.VirtualAddress)
		}
	}
	if start < imageEnd || start > bodyEnd || length < 4 ||
		length > bodyEnd-start || bodyEnd-start-length > 7 {
		return nil, errors.New("invalid embedded package bounds")
	}
	p := io.NewSectionReader(image, int64(start), int64(length))
	var sig [4]byte
	if _, err := p.ReadAt(sig[:], 0); err != nil || sig != [4]byte{'P', 'K', 3, 4} {
		return nil, errors.New("embedded package lacks ZIP header")
	}
	return p, nil
}
