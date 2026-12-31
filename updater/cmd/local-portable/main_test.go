package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"encoding/hex"
	"encoding/pem"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
)

func TestLocalPortableLifecycle(t *testing.T) {
	root := t.TempDir()
	payload := filepath.Join(root, "payload")
	old := filepath.Join(root, "CheZhiCampus")
	for _, d := range []string{payload, old} {
		if err := os.Mkdir(d, 0700); err != nil {
			t.Fatal(err)
		}
	}
	write := func(path string, raw []byte) {
		t.Helper()
		if err := os.WriteFile(path, raw, 0600); err != nil {
			t.Fatal(err)
		}
	}
	marker := filepath.Join(old, "original")
	write(marker, []byte("old untouched"))
	for _, name := range payloadNames {
		write(filepath.Join(payload, name), []byte(name))
	}
	write(filepath.Join(payload, payloadNames[1]), []byte("<configuration/>"))
	src := filepath.Join(root, "launch.cs")
	write(src, []byte("public static class Fixture { public static int Main(string[] args) { return args.Length == 1 && args[0] == \"--skip-startup-auto-connect\" ? 0 : 9; } }"))
	run := func(program string, args ...string) {
		t.Helper()
		if out, err := exec.Command(program, args...).CombinedOutput(); err != nil {
			t.Fatalf("%s: %v\n%s", filepath.Base(program), err, out)
		}
	}
	run(filepath.Join(os.Getenv("WINDIR"), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"),
		"/nologo", "/target:exe", "/platform:x64", "/out:"+filepath.Join(payload, payloadNames[0]), src)
	raw, err := draft(payload, strings.Repeat("a", 40), strings.Repeat("b", 40))
	if err != nil {
		t.Fatal(err)
	}
	public, private, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	key, err := x509.MarshalPKCS8PrivateKey(private)
	if err != nil {
		t.Fatal(err)
	}
	sig, err := sign(raw, pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: key}))
	if err != nil {
		t.Fatal(err)
	}
	trust := sha256.Sum256(public)
	publicHex, pin := hex.EncodeToString(public), hex.EncodeToString(trust[:])
	if _, err := verify(raw, sig, public, strings.Repeat("0", 64)); err == nil {
		t.Fatal("accepted unregistered key")
	}
	if _, err := verify([]byte(strings.Replace(string(raw), product, "CheZhiCampus", 1)), sig, public, pin); err == nil {
		t.Fatal("accepted an old product identity")
	}
	manifestPath, signaturePath := filepath.Join(root, "manifest.json"), filepath.Join(root, "manifest.sig")
	write(manifestPath, raw)
	write(signaturePath, sig)
	tool := filepath.Join(root, "local-portable.exe")
	run("go", "build", "-trimpath", "-o", tool, ".")
	toolBytes, err := os.ReadFile(tool)
	if err != nil {
		t.Fatal(err)
	}
	toolHash := sha256.Sum256(toolBytes)
	script, err := filepath.Abs(filepath.Join("..", "..", "Install-LocalPortable.ps1"))
	if err != nil {
		t.Fatal(err)
	}
	prefix := []string{"-NoProfile", "-File", script, "-Parent", root}
	install := append(append([]string{}, prefix...), "-Payload", payload, "-Manifest", manifestPath, "-Signature", signaturePath,
		"-PublicKey", publicHex, "-TrustedFingerprint", pin, "-Verifier", tool, "-VerifierSha256", hex.EncodeToString(toolHash[:]))
	dest := filepath.Join(root, product+"-"+version)
	// Alter the last file so the staging path has already copied three files.
	dll := filepath.Join(payload, payloadNames[3])
	write(dll, []byte("tampered"))
	if out, err := exec.Command("powershell.exe", install...).CombinedOutput(); err == nil {
		t.Fatalf("accepted corrupt payload: %s", out)
	}
	if _, err := os.Stat(dest); !os.IsNotExist(err) {
		t.Fatalf("published failed staging: %v", err)
	}
	glob, err := filepath.Glob(filepath.Join(root, ".CheZhiCampus-LocalPortable-stage-*"))
	if err != nil || len(glob) != 0 {
		t.Fatal("partial staging survived")
	}
	write(dll, []byte(payloadNames[3]))
	run("powershell.exe", install...)
	run(filepath.Join(dest, payloadNames[0]), "--skip-startup-auto-connect")
	if out, err := exec.Command("powershell.exe", install...).CombinedOutput(); err == nil {
		t.Fatalf("overwrote installed portable: %s", out)
	}
	run("powershell.exe", append(prefix, "-Retire")...)
	if _, err := os.Stat(dest); !os.IsNotExist(err) {
		t.Fatalf("retired directory still active: %v", err)
	}
	retired, err := filepath.Glob(filepath.Join(root, ".CheZhiCampus-LocalPortable-retired-*"))
	if err != nil || len(retired) != 1 {
		t.Fatal("no recoverable retired copy")
	}
	run(filepath.Join(retired[0], payloadNames[0]), "--skip-startup-auto-connect")
	original, err := os.ReadFile(marker)
	if err != nil || string(original) != "old untouched" {
		t.Fatal("old product directory modified")
	}
}
