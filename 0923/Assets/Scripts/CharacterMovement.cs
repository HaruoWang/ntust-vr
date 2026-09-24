// This code credits to Unity Animation Class

using UnityEngine;

public class CharacterMovement : MonoBehaviour
{
    [SerializeField] private float force = 9f;
    private Rigidbody rb;
    private Animator anim;
    private Vector3 movement;

    private void Awake()
    {
        rb = GetComponent<Rigidbody>();
        anim = GetComponentInChildren<Animator>();
        if (anim == null)
        {
            Debug.LogError("Can't Find Animator。");
        }
    }

    private void Update()
    {
        float horizontal = Input.GetAxis("Horizontal");
        float vertical = Input.GetAxis("Vertical");
        movement = new Vector3(
            horizontal,
            0f,
            vertical
        );

        movement = Vector3.ClampMagnitude(movement, 1f);
        if (anim != null)
        {
            anim.SetFloat("Speed", movement.magnitude);
        }
    }

    private void FixedUpdate()
    {
        rb.AddForce(
            movement * force,
            ForceMode.Force
        );
    }
}