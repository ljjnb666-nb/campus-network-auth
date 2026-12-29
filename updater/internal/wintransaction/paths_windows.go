//go:build windows

package wintransaction

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"syscall"
)

type DirectoryID struct {
	Volume uint32 `json:"volume"`
	Index  uint64 `json:"index"`
}

// DirectoryIdentity queries the object reached by a leased directory path.
func DirectoryIdentity(path string) (DirectoryID, error) {
	name, err := syscall.UTF16PtrFromString(path)
	if err != nil {
		return DirectoryID{}, err
	}
	handle, err := syscall.CreateFile(name, syscall.GENERIC_READ, syscall.FILE_SHARE_READ|syscall.FILE_SHARE_WRITE, nil,
		syscall.OPEN_EXISTING, syscall.FILE_FLAG_BACKUP_SEMANTICS|syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return DirectoryID{}, err
	}
	defer syscall.CloseHandle(handle)
	var info syscall.ByHandleFileInformation
	if err := syscall.GetFileInformationByHandle(handle, &info); err != nil {
		return DirectoryID{}, err
	}
	if info.FileAttributes&(syscall.FILE_ATTRIBUTE_DIRECTORY|syscall.FILE_ATTRIBUTE_REPARSE_POINT) != syscall.FILE_ATTRIBUTE_DIRECTORY {
		return DirectoryID{}, errors.New("invalid directory identity")
	}
	return DirectoryID{info.VolumeSerialNumber, uint64(info.FileIndexHigh)<<32 | uint64(info.FileIndexLow)}, nil
}

// LeaseDirectories holds each path component open without delete sharing
// before opening its child. Path-based readers cannot reach a substituted
// parent while these handles are held.
func LeaseDirectories(root string) (func(), error) {
	if !filepath.IsAbs(root) {
		return nil, errors.New("updater directory must be absolute")
	}
	root = filepath.Clean(root)
	volume := filepath.VolumeName(root)
	if len(volume) != 2 || volume[1] != ':' {
		return nil, errors.New("updater directory must be on a local drive")
	}
	current := volume + string(filepath.Separator)
	components := strings.Split(strings.TrimPrefix(root, current), string(filepath.Separator))
	var handles []syscall.Handle
	closeAll := func() {
		for i := len(handles) - 1; i >= 0; i-- {
			_ = syscall.CloseHandle(handles[i])
		}
	}
	for _, component := range components {
		if component == "" || strings.Contains(component, ":") {
			closeAll()
			return nil, errors.New("unsafe updater directory component")
		}
		current = filepath.Join(current, component)
		p, err := syscall.UTF16PtrFromString(current)
		if err != nil {
			closeAll()
			return nil, err
		}
		h, err := syscall.CreateFile(p, syscall.GENERIC_READ, syscall.FILE_SHARE_READ|syscall.FILE_SHARE_WRITE, nil,
			syscall.OPEN_EXISTING, syscall.FILE_FLAG_BACKUP_SEMANTICS|syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
		if err != nil {
			closeAll()
			return nil, err
		}
		handles = append(handles, h)
		var info syscall.ByHandleFileInformation
		if err := syscall.GetFileInformationByHandle(h, &info); err != nil ||
			info.FileAttributes&(syscall.FILE_ATTRIBUTE_DIRECTORY|syscall.FILE_ATTRIBUTE_REPARSE_POINT) != syscall.FILE_ATTRIBUTE_DIRECTORY {
			closeAll()
			return nil, errors.New("unsafe updater directory identity")
		}
	}
	return closeAll, nil
}

func OpenReadLocked(path string) (*os.File, error) {
	return OpenUpdateFile(path, syscall.GENERIC_READ, syscall.OPEN_EXISTING)
}

func OpenUpdateFile(path string, access, disposition uint32) (*os.File, error) {
	name, err := syscall.UTF16PtrFromString(path)
	if err != nil {
		return nil, err
	}
	handle, err := syscall.CreateFile(name, access, syscall.FILE_SHARE_READ, nil,
		disposition, syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return nil, err
	}
	var info syscall.ByHandleFileInformation
	err = syscall.GetFileInformationByHandle(handle, &info)
	if err != nil || info.FileAttributes&(syscall.FILE_ATTRIBUTE_DIRECTORY|syscall.FILE_ATTRIBUTE_REPARSE_POINT) != 0 || info.NumberOfLinks != 1 {
		_ = syscall.CloseHandle(handle)
		return nil, errors.New("unsafe staged package identity")
	}
	return os.NewFile(uintptr(handle), path), nil
}
