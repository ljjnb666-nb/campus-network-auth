//go:build windows

package wintransaction

import (
	"errors"
	"fmt"
	"io/fs"
	"path/filepath"

	"golang.org/x/sys/windows"
)

var ErrInsufficientSpace = errors.New("insufficient disk space for update and rollback")
var ErrFileInUse = errors.New("installed file is in use")

func freeBytes(directory string) (uint64, error) {
	name, err := windows.UTF16PtrFromString(directory)
	if err != nil {
		return 0, err
	}
	var available uint64
	err = windows.GetDiskFreeSpaceEx(name, &available, nil, nil)
	return available, err
}

func RequireFreeBytes(directory string, needed uint64) error {
	available, err := freeBytes(directory)
	if err != nil {
		return fmt.Errorf("query update volume capacity: %w", err)
	}
	if available < needed {
		return fmt.Errorf("%w: need %d bytes, available %d", ErrInsufficientSpace, needed, available)
	}
	return nil
}

// CheckReplaceable tests whether a Windows handle would block replacement.
// It never deletes or writes an installed file.
func CheckReplaceable(path string) error {
	return filepath.WalkDir(path, func(file string, entry fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		name, err := windows.UTF16PtrFromString(file)
		if err != nil {
			return err
		}
		handle, err := windows.CreateFile(name, windows.DELETE|windows.FILE_READ_ATTRIBUTES,
			windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE, nil, windows.OPEN_EXISTING,
			windows.FILE_FLAG_BACKUP_SEMANTICS|windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
		if errors.Is(err, windows.ERROR_SHARING_VIOLATION) || errors.Is(err, windows.ERROR_LOCK_VIOLATION) {
			return fmt.Errorf("%w: %s", ErrFileInUse, entry.Name())
		}
		if err != nil {
			return err
		}
		var info windows.ByHandleFileInformation
		infoErr := windows.GetFileInformationByHandle(handle, &info)
		closeErr := windows.CloseHandle(handle)
		if err := errors.Join(infoErr, closeErr); err != nil {
			return err
		}
		if info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 || (!entry.IsDir() && info.NumberOfLinks != 1) {
			return errors.New("unsafe installed path")
		}
		return nil
	})
}
