//go:build windows

// Package wintransaction protects updater journals and serializes access to an
// installed desktop across Windows processes and sessions of the same user.
package wintransaction

import (
	"errors"
	"os"
	"path/filepath"
	"unsafe"

	"golang.org/x/sys/windows"
)

const RootName = "CheZhi.Update.Transactions"
const lockName = "desktop-install.lock"
const fileAllAccess = windows.STANDARD_RIGHTS_REQUIRED | windows.SYNCHRONIZE | 0x1ff

var ErrDesktopBusy = errors.New("desktop or installer is already active")

func currentUser() (*windows.SID, error) {
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		return nil, err
	}
	return user.User.Sid, nil
}

func privateAttributes(user *windows.SID, directory bool) (*windows.SecurityAttributes, error) {
	flags := ""
	if directory {
		flags = "OICI"
	}
	id := user.String()
	sd, err := windows.SecurityDescriptorFromString("O:" + id + "D:P(A;" + flags + ";FA;;;" + id + ")(A;" + flags + ";FA;;;SY)")
	if err != nil {
		return nil, err
	}
	return &windows.SecurityAttributes{
		Length: uint32(unsafe.Sizeof(windows.SecurityAttributes{})), SecurityDescriptor: sd,
	}, nil
}

func validateACL(handle windows.Handle, user *windows.SID, directory bool) error {
	sd, err := windows.GetSecurityInfo(handle, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		return err
	}
	owner, _, err := sd.Owner()
	if err != nil || owner == nil || !owner.Equals(user) {
		return errors.New("update transaction is not owned by the current user")
	}
	control, _, err := sd.Control()
	if err != nil || control&windows.SE_DACL_PROTECTED == 0 {
		return errors.New("update transaction inherits unverified permissions")
	}
	dacl, _, err := sd.DACL()
	if err != nil || dacl == nil || dacl.AceCount != 2 {
		return errors.New("update transaction ACL is not private")
	}
	flags := uint8(0)
	if directory {
		flags = windows.OBJECT_INHERIT_ACE | windows.CONTAINER_INHERIT_ACE
	}
	haveUser, haveSystem := false, false
	for i := uint32(0); i < uint32(dacl.AceCount); i++ {
		var ace *windows.ACCESS_ALLOWED_ACE
		if err := windows.GetAce(dacl, i, &ace); err != nil || ace == nil ||
			ace.Header.AceType != windows.ACCESS_ALLOWED_ACE_TYPE || ace.Header.AceFlags != flags || ace.Mask != fileAllAccess {
			return errors.New("unexpected update transaction permission")
		}
		sid := (*windows.SID)(unsafe.Pointer(&ace.SidStart))
		switch {
		case sid.Equals(user):
			haveUser = true
		case sid.IsWellKnown(windows.WinLocalSystemSid):
			haveSystem = true
		}
	}
	if !haveUser || !haveSystem {
		return errors.New("unexpected update transaction principal")
	}
	return nil
}

// EnsurePrivateDirectory creates a directory with an explicit ACL. An
// existing directory is accepted only with the same owner and restrictions.
// The caller must hold a directory lease on the parent.
func EnsurePrivateDirectory(path string) error {
	user, err := currentUser()
	if err != nil {
		return err
	}
	attributes, err := privateAttributes(user, true)
	if err != nil {
		return err
	}
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return err
	}
	if err := windows.CreateDirectory(name, attributes); err != nil && !errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
		return err
	}
	h, err := windows.CreateFile(name, windows.READ_CONTROL, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE, nil,
		windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT|windows.FILE_FLAG_BACKUP_SEMANTICS, 0)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(h)
	var info windows.ByHandleFileInformation
	if err := windows.GetFileInformationByHandle(h, &info); err != nil ||
		info.FileAttributes&(windows.FILE_ATTRIBUTE_DIRECTORY|windows.FILE_ATTRIBUTE_REPARSE_POINT) != windows.FILE_ATTRIBUTE_DIRECTORY {
		return errors.New("unexpected update transaction directory type")
	}
	return validateACL(h, user, true)
}

// Acquire excludes cooperating desktop and installer processes. It never
// terminates a process or waits for a process that may be authenticating.
// The caller must hold a private directory lease on root.
func Acquire(root string) (*os.File, error) {
	user, err := currentUser()
	if err != nil {
		return nil, err
	}
	attributes, err := privateAttributes(user, false)
	if err != nil {
		return nil, err
	}
	path := filepath.Join(root, lockName)
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return nil, err
	}
	h, err := windows.CreateFile(name, windows.GENERIC_READ|windows.GENERIC_WRITE|windows.READ_CONTROL, 0, attributes,
		windows.OPEN_ALWAYS, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if errors.Is(err, windows.ERROR_SHARING_VIOLATION) {
		return nil, ErrDesktopBusy
	}
	if err != nil {
		return nil, err
	}
	var info windows.ByHandleFileInformation
	if err := windows.GetFileInformationByHandle(h, &info); err != nil ||
		info.FileAttributes&(windows.FILE_ATTRIBUTE_DIRECTORY|windows.FILE_ATTRIBUTE_REPARSE_POINT) != 0 || info.NumberOfLinks != 1 {
		_ = windows.CloseHandle(h)
		return nil, errors.New("unexpected update lock identity")
	}
	if err := validateACL(h, user, false); err != nil {
		_ = windows.CloseHandle(h)
		return nil, err
	}
	return os.NewFile(uintptr(h), path), nil
}
