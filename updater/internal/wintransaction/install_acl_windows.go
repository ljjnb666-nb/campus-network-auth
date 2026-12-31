package wintransaction

import (
	"errors"
	"io/fs"
	"path/filepath"
	"unsafe"

	"golang.org/x/sys/windows"
)

var ErrUnsafeInstallACL = errors.New("installation permissions allow an untrusted owner or modification")

const trustedInstallerSID = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"

// Ancestors may allow users to create siblings. They may not allow removal
// of children or replacement/reconfiguration of an ancestor itself.
const ancestorMutation = uint32(0x50000150 | windows.DELETE | windows.WRITE_DAC | windows.WRITE_OWNER)
const treeMutation = ancestorMutation | 0x6

func trustedInstallSID(sid, user *windows.SID) bool {
	return sid != nil && (sid.Equals(user) || sid.IsWellKnown(windows.WinLocalSystemSid) ||
		sid.IsWellKnown(windows.WinBuiltinAdministratorsSid) || sid.String() == trustedInstallerSID)
}

func checkInstallACL(path string, user *windows.SID, mask uint32) error {
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return err
	}
	h, err := windows.CreateFile(name, windows.READ_CONTROL, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE,
		nil, windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS|windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(h)
	var info windows.ByHandleFileInformation
	if err := windows.GetFileInformationByHandle(h, &info); err != nil {
		return err
	}
	if info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 ||
		info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY == 0 && info.NumberOfLinks != 1 {
		return ErrUnsafeInstallACL
	}
	sd, err := windows.GetSecurityInfo(h, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		return err
	}
	owner, _, err := sd.Owner()
	if err != nil || !trustedInstallSID(owner, user) {
		return ErrUnsafeInstallACL
	}
	dacl, _, err := sd.DACL()
	if err != nil || dacl == nil {
		return ErrUnsafeInstallACL
	}
	for index := uint32(0); index < uint32(dacl.AceCount); index++ {
		var ace *windows.ACCESS_ALLOWED_ACE
		if err := windows.GetAce(dacl, index, &ace); err != nil || ace == nil {
			return ErrUnsafeInstallACL
		}
		if uint32(ace.Mask)&mask == 0 {
			continue
		}
		inheritedOnly := ace.Header.AceFlags&windows.INHERIT_ONLY_ACE != 0
		if inheritedOnly && (mask == ancestorMutation || ace.Header.AceFlags&(windows.OBJECT_INHERIT_ACE|windows.CONTAINER_INHERIT_ACE) == 0) {
			continue
		}
		switch ace.Header.AceType {
		case windows.ACCESS_DENIED_ACE_TYPE, 6, 10, 12: // deny, object deny, callback deny
			continue
		case windows.ACCESS_ALLOWED_ACE_TYPE:
			sid := (*windows.SID)(unsafe.Pointer(&ace.SidStart))
			if trustedInstallSID(sid, user) || inheritedOnly && sid.IsWellKnown(windows.WinCreatorOwnerSid) {
				continue
			}
		}
		return ErrUnsafeInstallACL
	}
	return nil
}

func CheckInstallationACL(root string) error {
	user, err := currentUser()
	if err != nil {
		return err
	}
	for p := filepath.Dir(root); ; p = filepath.Dir(p) {
		if err := checkInstallACL(p, user, ancestorMutation); err != nil {
			return err
		}
		if p == filepath.Dir(p) {
			break
		}
	}
	return filepath.WalkDir(root, func(path string, _ fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		return checkInstallACL(path, user, treeMutation)
	})
}
