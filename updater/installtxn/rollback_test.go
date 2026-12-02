package installtxn

import (
	"crypto/sha256"
	"encoding/hex"
	"io"
	"os"
	"path/filepath"
	"testing"
)

func TestOpenRollbackRevalidatesReturnBytes(t *testing.T) {
	dir := t.TempDir()
	body := []byte("verified rollback package fixture")
	sum := sha256.Sum256(body)
	path := filepath.Join(dir, rollbackPackage)
	if err := os.WriteFile(path, body, 0600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, rollbackDigest), []byte(hex.EncodeToString(sum[:])), 0600); err != nil {
		t.Fatal(err)
	}
	file, err := OpenRollback(dir, os.Open)
	if err != nil {
		t.Fatal(err)
	}
	actual, err := io.ReadAll(file)
	file.Close()
	if err != nil || string(actual) != string(body) {
		t.Fatalf("retained bytes unavailable: %v", err)
	}
	body[0] ^= 1
	if err := os.WriteFile(path, body, 0600); err != nil {
		t.Fatal(err)
	}
	if file, err := OpenRollback(dir, os.Open); err == nil {
		file.Close()
		t.Fatal("changed rollback package accepted")
	}
}
