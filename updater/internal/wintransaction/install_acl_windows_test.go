package wintransaction

import (
	"errors"
	"os"
	"path/filepath"
	"testing"

	"golang.org/x/sys/windows"
)

func TestInstallationACL(t *testing.T) {
	parent := t.TempDir()
	root := filepath.Join(parent, "product")
	if err := os.Mkdir(root, 0700); err != nil {
		t.Fatal(err)
	}
	file := filepath.Join(root, "application.exe")
	if err := os.WriteFile(file, nil, 0600); err != nil {
		t.Fatal(err)
	}
	user, err := currentUser()
	if err != nil {
		t.Fatal(err)
	}
	set := func(path, grant string) {
		t.Helper()
		sd, err := windows.SecurityDescriptorFromString("D:P(A;;FA;;;" + user.String() + ")(A;;FA;;;SY)" + grant)
		if err != nil {
			t.Fatal(err)
		}
		acl, _, err := sd.DACL()
		if err != nil {
			t.Fatal(err)
		}
		err = windows.SetNamedSecurityInfo(path, windows.SE_FILE_OBJECT, windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, acl, nil)
		if err != nil {
			t.Fatal(err)
		}
	}
	set(root, "")
	set(file, "")
	set(parent, "(A;;0x6;;;BU)")
	if err := CheckInstallationACL(root); err != nil {
		t.Fatalf("ancestor sibling creation should be accepted: %v", err)
	}
	set(parent, "(A;;0x40;;;BU)")
	if err := CheckInstallationACL(root); !errors.Is(err, ErrUnsafeInstallACL) {
		t.Fatalf("ancestor child deletion must be refused: %v", err)
	}
	set(parent, "")
	set(file, "(A;;0x2;;;BU)")
	if err := CheckInstallationACL(root); !errors.Is(err, ErrUnsafeInstallACL) {
		t.Fatalf("shared writable file must be refused: %v", err)
	}
	set(file, "")
	set(root, "(A;OIIO;0x2;;;BU)")
	if err := CheckInstallationACL(root); !errors.Is(err, ErrUnsafeInstallACL) {
		t.Fatalf("inheritable shared writes to future files must be refused: %v", err)
	}
	set(root, "(A;;0x2;;;BU)")
	if err := CheckInstallationACL(root); !errors.Is(err, ErrUnsafeInstallACL) {
		t.Fatalf("shared writable installation must be refused: %v", err)
	}
}
