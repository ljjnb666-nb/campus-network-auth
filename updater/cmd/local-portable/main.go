package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/sha256"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
)

const product = "CheZhiCampus-LocalPortable"
const schema = "chezhi.windows.local-portable.v1"
const version = "1.0.0"
const maxPayload = 64 << 20

var payloadNames = []string{
	"CheZhi-LicensedCandidate.exe",
	"CheZhi-LicensedCandidate.exe.config",
	"candidate-manifest.json",
	"chezhi_license_sdk.dll",
}

type fileClaim struct {
	Name   string `json:"name"`
	Bytes  int64  `json:"bytes"`
	SHA256 string `json:"sha256"`
}

type manifest struct {
	Schema          string      `json:"schema"`
	Product         string      `json:"product"`
	Version         string      `json:"version"`
	DesktopCommit   string      `json:"desktop_commit"`
	NativeSDKCommit string      `json:"native_sdk_commit"`
	EntryArgument   string      `json:"entry_argument"`
	Files           []fileClaim `json:"files"`
}

var commitPattern = regexp.MustCompile("^[0-9a-f]{40}$")
var digestPattern = regexp.MustCompile("^[0-9a-f]{64}$")

func inspect(directory, name string, destination io.Writer) (fileClaim, error) {
	path := filepath.Join(directory, name)
	info, err := os.Lstat(path)
	if err != nil {
		return fileClaim{}, err
	}
	if !info.Mode().IsRegular() || info.Size() <= 0 || info.Size() > maxPayload {
		return fileClaim{}, fmt.Errorf("invalid payload file %s", name)
	}
	src, err := os.Open(path)
	if err != nil {
		return fileClaim{}, err
	}
	defer src.Close()
	opened, err := src.Stat()
	if err != nil || !os.SameFile(info, opened) {
		return fileClaim{}, fmt.Errorf("payload changed while opening %s", name)
	}
	hash := sha256.New()
	size, err := io.Copy(io.MultiWriter(hash, destination), io.LimitReader(src, maxPayload+1))
	if err != nil || size != info.Size() {
		return fileClaim{}, fmt.Errorf("payload changed while reading %s", name)
	}
	return fileClaim{name, size, hex.EncodeToString(hash.Sum(nil))}, nil
}

func draft(directory, desktop, sdk string) ([]byte, error) {
	if !commitPattern.MatchString(desktop) || !commitPattern.MatchString(sdk) {
		return nil, errors.New("expected frozen desktop and native SDK commits")
	}
	m := manifest{schema, product, version, desktop, sdk, "--skip-startup-auto-connect", nil}
	for _, name := range payloadNames {
		claim, err := inspect(directory, name, io.Discard)
		if err != nil {
			return nil, err
		}
		m.Files = append(m.Files, claim)
	}
	return json.MarshalIndent(m, "", "  ")
}

func validate(data []byte) (manifest, error) {
	var m manifest
	if len(data) > 8192 || json.Unmarshal(data, &m) != nil {
		return m, errors.New("invalid manifest")
	}
	canonical, err := json.MarshalIndent(m, "", "  ")
	if err != nil || !bytes.Equal(data, canonical) || m.Schema != schema || m.Product != product ||
		m.Version != version || m.EntryArgument != "--skip-startup-auto-connect" ||
		!commitPattern.MatchString(m.DesktopCommit) || !commitPattern.MatchString(m.NativeSDKCommit) ||
		len(m.Files) != len(payloadNames) {
		return m, errors.New("invalid portable identity or manifest")
	}
	for i, f := range m.Files {
		if f.Name != payloadNames[i] || f.Bytes < 1 || f.Bytes > maxPayload || !digestPattern.MatchString(f.SHA256) {
			return m, errors.New("unexpected portable file set")
		}
	}
	return m, nil
}

func writeNew(path string, data []byte) error {
	f, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	_, writeErr := f.Write(data)
	closeErr := f.Close()
	return errors.Join(writeErr, closeErr)
}

func sign(data, pemData []byte) ([]byte, error) {
	if _, err := validate(data); err != nil {
		return nil, err
	}
	block, rest := pem.Decode(pemData)
	if block == nil || block.Type != "PRIVATE KEY" || len(rest) != 0 {
		return nil, errors.New("expected a single PKCS#8 portable signing key")
	}
	defer clear(block.Bytes)
	key, err := x509.ParsePKCS8PrivateKey(block.Bytes)
	private, ok := key.(ed25519.PrivateKey)
	if err != nil || !ok {
		return nil, errors.New("expected an Ed25519 portable signing key")
	}
	defer clear(private)
	return ed25519.Sign(private, data), nil
}

func verify(data, signature, public []byte, fingerprint string) (manifest, error) {
	m, err := validate(data)
	if err != nil {
		return m, err
	}
	sum := sha256.Sum256(public)
	if len(public) != ed25519.PublicKeySize || !digestPattern.MatchString(fingerprint) ||
		hex.EncodeToString(sum[:]) != fingerprint || !ed25519.Verify(ed25519.PublicKey(public), data, signature) {
		return m, errors.New("portable signature or independent public key fingerprint mismatch")
	}
	return m, nil
}

// A successful copy leaves the staging directory ready for a guarded,
// same-volume move. A partial or mismatched copy must never be launched.
func checkFiles(m manifest, directory, staging string) error {
	for _, want := range m.Files {
		var dst io.Writer = io.Discard
		var f *os.File
		if staging != "" {
			file, err := os.OpenFile(filepath.Join(staging, want.Name), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
			if err != nil {
				return err
			}
			f, dst = file, file
		}
		got, err := inspect(directory, want.Name, dst)
		if f != nil {
			err = errors.Join(err, f.Close())
		}
		if err != nil {
			return err
		}
		if got != want {
			return fmt.Errorf("payload mismatch: %s", want.Name)
		}
	}
	return nil
}

func run(args []string) error {
	if len(args) == 5 && args[0] == "draft" {
		data, err := draft(args[1], args[2], args[3])
		if err != nil {
			return err
		}
		return writeNew(args[4], data)
	}
	if len(args) == 5 && args[0] == "sign" {
		data, err := os.ReadFile(args[1])
		if err != nil {
			return err
		}
		m, err := validate(data)
		if err != nil {
			return err
		}
		if err := checkFiles(m, args[2], ""); err != nil {
			return err
		}
		key, err := os.ReadFile(args[3])
		if err != nil {
			return err
		}
		defer clear(key)
		signature, err := sign(data, key)
		if err != nil {
			return err
		}
		return writeNew(args[4], signature)
	}
	if (len(args) == 6 || len(args) == 7) && args[0] == "verify" {
		data, err := os.ReadFile(args[2])
		if err != nil {
			return err
		}
		sig, err := os.ReadFile(args[3])
		if err != nil {
			return err
		}
		public, err := hex.DecodeString(args[4])
		if err != nil {
			return err
		}
		m, err := verify(data, sig, public, args[5])
		if err != nil {
			return err
		}
		staging := ""
		if len(args) == 7 {
			staging = args[6]
		}
		return checkFiles(m, args[1], staging)
	}
	return errors.New("usage: local-portable draft DIR DESKTOP_SHA SDK_SHA NEW_MANIFEST | sign MANIFEST DIR KEY_PEM NEW_SIG | verify DIR MANIFEST SIG PUBLIC_HEX PUBLIC_SHA256 [EMPTY_STAGING_DIR]")
}

func main() {
	if err := run(os.Args[1:]); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	fmt.Println("PASS " + os.Args[1] + " " + product + " " + version)
}
