package startup

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"io"
	"os/exec"
	"time"
)

var ErrInvalidReceipt = errors.New("candidate startup receipt missing or invalid")

// Receipt keeps a candidate suspended before interactive startup until the
// caller persists its installation decision. Losing the parent closes stdin.
type Receipt struct {
	input io.WriteCloser
	done  chan error
}

func Start(executable, directory, version string, env []string, timeout time.Duration) (*Receipt, error) {
	var random [32]byte
	if _, err := rand.Read(random[:]); err != nil {
		return nil, err
	}
	nonce := hex.EncodeToString(random[:])
	expected := []byte("health-v1 " + version + " " + nonce + "\n")
	cmd := exec.Command(executable, "--chezhi-update-health", nonce)
	cmd.Dir = directory
	cmd.Env = env
	input, err := cmd.StdinPipe()
	if err != nil {
		return nil, err
	}
	output, err := cmd.StdoutPipe()
	if err != nil {
		input.Close()
		return nil, err
	}
	if err = cmd.Start(); err != nil {
		input.Close()
		output.Close()
		return nil, err
	}

	read := make(chan bool, 1)
	go func() {
		actual := make([]byte, len(expected))
		_, err := io.ReadFull(output, actual)
		read <- err == nil && bytes.Equal(actual, expected)
	}()
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	var healthy bool
	select {
	case healthy = <-read:
	case <-timer.C:
	}
	output.Close()
	receipt := &Receipt{input: input, done: make(chan error, 1)}
	go func() { receipt.done <- cmd.Wait() }()
	if !healthy {
		receipt.Abort()
		select {
		case <-receipt.done:
		case <-time.After(3 * time.Second):
			// Only terminate the child created for this check. It has received
			// no commit and cannot enter the interactive application.
			_ = cmd.Process.Kill()
			<-receipt.done
		}
		return nil, ErrInvalidReceipt
	}
	return receipt, nil
}

func (r *Receipt) Commit() error {
	_, err := io.WriteString(r.input, "commit\n")
	return errors.Join(err, r.input.Close())
}

func (r *Receipt) Abort() { _ = r.input.Close() }

// Wait is used by the isolated fixture, which exits after acknowledgment.
func (r *Receipt) Wait(timeout time.Duration) error {
	select {
	case err := <-r.done:
		return err
	case <-time.After(timeout):
		return errors.New("candidate did not exit")
	}
}
